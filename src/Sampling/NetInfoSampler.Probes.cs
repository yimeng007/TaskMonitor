// ─────────────────────────────────────────────────────────────────────────────
// TaskMonitor · 个人修改版（yimeng007/TaskMonitor）
// 上游：linesoft2/TaskMonitor（Apache-2.0）—— 本分支已作修改，改动见 CHANGELOG.md
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace task_monitor
{
    /// <summary>延迟探测：网关/公网 ICMP ping（3 次滑动中位数，失败沿用上次值并标 stale）、
    /// TCP 握手兜底（ICMP 被拦时）。</summary>
    internal sealed partial class NetInfoSampler
    {
        // 延迟探测用 3 次成功采样滑动窗口（取中位数抗尖峰）；失败沿用上次有效值并标 stale，
        // 下一拍继续试。文档（.NET Framework 4.8 Ping.Send(String, Int32)）：timeout 只计
        // 「发出 echo 之后」的等待，域名目标在 Send 内先做 DNS 解析、这段不在 timeout 内
        // （在轮询线程上，不占任务栏 STA）。纯 IP 目标（降级链末位）可绕过 DNS。
        // 每次调用新建 Ping 实例并 using 释放，符合文档「同实例不可并发请求」约束。
        private readonly System.Collections.Generic.Queue<long> _gwSamples = new System.Collections.Generic.Queue<long>();
        private readonly System.Collections.Generic.Queue<long> _pubSamples = new System.Collections.Generic.Queue<long>();
        private long _gwLast = -1, _pubLast = -1;
        // 上一轮**探测结果**里的 stale 标记。快发布时连它一起沿用，
        // 这样两拍之间显示不会在 "6 ms" / "~6 ms" 之间来回跳（~ 只代表"上一轮没探到"）。
        private bool _gwLastStale, _pubLastStale;

        // 关闭时用来打断在飞的 HTTP 请求：HttpWebRequest 的超时是 3 秒，而退出只等 1 秒，
        // 不打断就会出现「采样线程停止等待超时」、进程多留 1 秒（2026-11-16 实测 808ms）。
        // Abort() 可从任意线程调用，会让阻塞中的 GetResponse/ReadToEnd 立刻抛异常。
        private volatile System.Net.HttpWebRequest _reqV4InFlight;
        private volatile System.Net.HttpWebRequest _reqV6InFlight;
        // 地区查询（cip.cc）也要登记：它是最容易在退出时正开着的一路 —— 启动后紧接着
        // 就会查一次地区，用户往往正好在这个窗口里退出（2026-11-16 VM 日志：
        // 第一次退出 39ms 正常，第二次因为地区查询在飞又飙到 1017ms）。
        private volatile System.Net.HttpWebRequest _reqGeoInFlight;

        // 在飞的 ICMP 探测（网关 / 公网各一次，同一线程内先后执行，一个字段够用）。
        // Ping 没有取消接口，但 Dispose() 会让阻塞中的 Send 立刻抛异常 —— 我们正是靠它
        // 把「退出时还要等 1 秒」的最后一路（PingTimeoutMs = 1000）也打断
        // （2026-11-16 VM 日志：三次退出里两次 20ms、一次正好 1039ms）。
        private volatile System.Net.NetworkInformation.Ping _pingInFlight;

        /// <summary>公网 IP 连续失败次数：决定下一次重试要等多久（成功即清零）。</summary>
        private int _publicIpFailStreak;
        private int _rttFailLogs;   // 延迟「从未成功」日志的限流计数
        private int _geoFailLogs;   // 地区查询失败日志的限流计数
        /// <summary>上一拍是否经代理 + 代理来源串；用于「开关代理」时立刻重查出口 IP。</summary>
        private volatile string _lastProxyNote;

        /// <summary>代理态下连续成功次数 —— 决定走 15s / 30s / 60s 哪一档（换 IP 或开关代理时清零）。</summary>
        private int _proxyStreak;

        /// <summary>经代理时的端点轮换游标：每次查询从不同端点起步，
        /// 把请求摊到多个服务上（避免总打第一个，也避免单个服务把我们限流）。</summary>
        private int _proxiedStart;

        /// <summary>
        /// 「换节点后可点刷新」提示的当前状态。取值就是 <c>info.ProxyNote != null</c>。
        /// <para>判定原则：**开关代理要"立刻"反映**，不能挂粘滞 ——
        /// 关掉代理后提示还赖着 5 秒，比闪一下更让人困惑。</para>
        /// <para>原文档还写「第一遍拿不到就立刻用注册表再读一次」，
        /// 那次重复调用已在同日删除（详见 ProxyNote 赋值处的注释），本处说明同步更正。</para>
        /// </summary>
        private bool _proxyHintOn;

        /// <summary>
        /// 公网延迟探测：先试上次探通的目标（命中率高、少打请求）；不通则按降级链
        /// （baidu → qq → 223.5.5.5）全试，探通即记住；全不通清空记忆。
        /// </summary>
        private long ProbePublic(out bool stale, out bool tcp)
        {
            stale = false;
            tcp = false;

            if (!string.IsNullOrEmpty(_pubHostChosen))
            {
                long rtt = ProbeSmooth(_pubHostChosen, _pubSamples, ref _pubLast, out stale, out tcp,
                                       allowTcpFallback: true);
                if (rtt >= 0) return rtt;
                _pubHostChosen = null;
            }

            foreach (string host in PublicProbeHosts)
            {
                long rtt = ProbeSmooth(host, _pubSamples, ref _pubLast, out stale, out tcp,
                                       allowTcpFallback: true);
                if (rtt >= 0)
                {
                    _pubHostChosen = host;
                    Logger.Debug(Logger.LogChannel.Net, $"公网延迟探测目标切换为 {host}");
                    return rtt;
                }
            }

            Logger.Debug(Logger.LogChannel.Net, "公网延迟：全部探测目标都不通");
            return -1;
        }

        /// <summary>
        /// 探测一次并平滑：成功 → 入窗、取中位数、stale=false；失败 → 沿用上次有效值、stale=true。
        /// 为什么取中位数而不是平均：ICMP 偶发尖峰（几十 ms）会把平均值拉高，中位数不受影响。
        /// why keep-last：一次超时就显示 "—" 会让延迟看起来忽有忽无，用户无法判断"是真的差还是探测失败"
        /// （2026-11-16 实测）。显示 "~12 ms" 表示"上次测到的值，本次未取到"。
        /// </summary>
        private long ProbeSmooth(string hostOrAddress,
                                        System.Collections.Generic.Queue<long> ring,
                                        ref long last, out bool stale, out bool viaTcp,
                                        bool allowTcpFallback)
        {
            viaTcp = false;
            long rtt = string.IsNullOrEmpty(hostOrAddress) ? -1 : ProbeRttMs(hostOrAddress);
            if (rtt >= 0)
            {
                ring.Enqueue(rtt);
                while (ring.Count > 3) ring.Dequeue();
                var arr = ring.ToArray();
                System.Array.Sort(arr);
                last = arr[arr.Length / 2];
                stale = false;
                return last;
            }

            // ICMP 没回包。两种处理：
            //   ① 历史上有过 ICMP 成功 → 说明只是这次丢了，沿用上次值并标 stale（口径保持一致）；
            //   ② 从来没有过 ICMP 成功 → 多半是网络/防火墙整体拦 ICMP（虚拟机 NAT 很常见），
            //      改用 TCP 443 握手量一次，给个能看的数（口径不同，UI 会显示 "≈"）。
            if (ring.Count == 0 && allowTcpFallback)
            {
                long tcp = ProbeTcpMs(hostOrAddress, 443);
                if (tcp >= 0) { stale = false; viaTcp = true; return tcp; }
            }

            stale = true;
            if (last < 0 && _rttFailLogs < 3)
            {
                _rttFailLogs++;
                Logger.Debug(Logger.LogChannel.Net, $"延迟探测失败且从无成功值（host={hostOrAddress}）——界面显示 —，下一拍继续试");
            }
            return last;      // -1 = 从未成功过（UI 显示 —）
        }

        /// <summary>
        /// 用 TCP 三次握手量延迟（只作 ICMP 的兜底）：
        /// <c>ConnectAsync</c> 到 443，等 <see cref="TcpProbeTimeoutMs"/>，成功则取握手耗时。
        /// 不依赖 ICMP 是否被拦；对目标就是一次正常的 HTTPS 连接，随即关闭。
        /// </summary>
        private static long ProbeTcpMs(string host, int port)
        {
            System.Net.Sockets.TcpClient client = null;
            try
            {
                client = new System.Net.Sockets.TcpClient();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var task = client.ConnectAsync(host, port);

                if (!task.Wait(TcpProbeTimeoutMs))
                {
                    // **超时不能在这里 Dispose**（2026-11-16 崩溃修复）：
                    // 连接任务还在飞，client 一释放，任务完成时 EndConnect 会读到空状态抛
                    // NullReferenceException；而那个异常没有 await 观察，终结器线程会重新
                    // 抛出 → 「程序遇到未处理的异常」直接弹崩溃框。
                    // 正确做法：挂一个续体，等任务真结束再观察异常 + 释放。
                    var c2 = client;
                    client = null;                       // 交给续体释放，避免 finally 重复 Dispose
                    task.ContinueWith(tt =>
                    {
                        var observed = tt.Exception;     // 显式观察，消除“未观察的任务异常”
                        try { c2.Dispose(); } catch { /* 对象可能已释放 */ }
                    }, System.Threading.CancellationToken.None,
                       System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                       System.Threading.Tasks.TaskScheduler.Default);
                    return -1;
                }

                sw.Stop();
                return client.Connected ? sw.ElapsedMilliseconds : -1;
            }
            catch { return -1; }
            finally
            {
                try { client?.Dispose(); } catch { /* 对象可能已释放 */ }
            }
        }

        private long ProbeRttMs(string hostOrAddress)
        {
            try
            {
                using (var p = new Ping())
                {
                    _pingInFlight = p;                       // 退出时 Dispose 它，打断阻塞
                    try
                    {
                        PingReply reply = p.Send(hostOrAddress, PingTimeoutMs);
                        return reply != null && reply.Status == IPStatus.Success ? reply.RoundtripTime : -1;
                    }
                    finally { _pingInFlight = null; }
                }
            }
            catch { return -1; }
        }
    }
}
