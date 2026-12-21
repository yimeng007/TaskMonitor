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
    /// <summary>公网 IP / 地区查询与解析：HTTP 探测（公网 IPv4/IPv6）、地区三级链（pconline/cip.cc/ipwho.is）、
    /// Wi-Fi 文本格式化（PHY/频段）。</summary>
    internal sealed partial class NetInfoSampler
    {
        // ── 地区：复用 cip.cc 的「地址 / 运营商」，按 IP 缓存 10 分钟 ──────────────────
        // 只在 IP 变了或缓存过期时查一次；失败一律静默（地区是锦上添花，不能影响 IP 显示）。
        // 响应是键值纯文本（制表符分隔）：
        //     IP<TAB>: 203.0.113.45
        //     地址<TAB>: 中国 山东
        //     运营商<TAB>: 电信
        // （IP 为文档示例地址，非真实用户地址）
        private const int GeoCacheMinutes = 10;
        private const int GeoTimeoutMs = 2500;
        /// <summary>地区查询失败后的重试间隔（成功则按 GeoCacheMinutes 缓存）。</summary>
        private const int GeoRetryMs = 30_000;

        private void MaybeFetchGeo(long nowMs)
        {
            if (!_publicIpLookupEnabled) return;
            if (_publicIp == null) return;
            bool sameIp = string.Equals(_geoIp, _publicIp, StringComparison.Ordinal);
            if (sameIp && nowMs - _geoFetchedAtMs < GeoCacheMinutes * 60_000L) return;

            string label = FetchGeo(_publicIp);
            if (label == null)
            {
                // **失败不要占满 10 分钟缓存**（2026-11-16 实测）：cip.cc 会间歇返回 503，
                // 以前一次失败就把 _geoFetchedAtMs 也写掉 → 接下来 10 分钟都不再查，
                // 用户看到的是「地区那一行永远空着」。改成失败只退避 30 秒。
                _geoFetchedAtMs = nowMs - GeoCacheMinutes * 60_000L + GeoRetryMs;
                if (_geoFailLogs < 3)
                {
                    _geoFailLogs++;
                    Logger.Debug(Logger.LogChannel.Net, $"地区查询失败（IP={_publicIp}）——{GeoRetryMs / 1000} 秒后重试");
                }
                return;
            }
            _geoFetchedAtMs = nowMs;                  // 成功才记满 10 分钟
            _geoIp = _publicIp;
            _geoLabel = label;
        }

        /// <summary>「中国 山东 · 电信」；解析不到返回 null。</summary>
        // 地区查询：三级链，按「速度 + 中文质量」排序（2026-11-16 实测数据）：
        //   pconline 0.22s 简体（省+市+运营商）→ cip.cc 0.6s 简体但间歇 503 → ipwho.is 0.8s 繁体兜底
        // 被淘汰的：ip-api.com（连测两次 8 秒超时、且免费版仅 HTTP）、api.vore.top（超时）、
        //           ip.cn（302 跳转）、ip.sb（全英文）。
        private string FetchGeo(string ip)
        {
            // 顺序按是否经代理切换（2026-11-23 实测）：
            //   直连 pconline 0.24~0.35s、cip.cc 0.15~0.85s、ipwho.is 0.70~1.44s
            //   代理 pconline 1.08~4.68s、cip.cc 0.51~0.56s、ipwho.is 0.49~0.50s
            // 国内站点过代理要绕去国外再回来，所以代理下先问 cip.cc / ipwho.is。
            bool viaProxy = !string.IsNullOrEmpty(_lastProxyNote);

            string[] order = viaProxy
                ? new[] { "cip", "ipwho", "pconline" }
                : new[] { "pconline", "cip", "ipwho" };

            string best = null;
            int epoch = _adapterEpoch;
            foreach (string src in order)
            {
                if (_stopping || epoch != _adapterEpoch) return null;   // 断网/换卡/退出：不再试下一个端点
                string label = src == "pconline" ? FetchGeoPconline(ip)
                             : src == "cip" ? FetchGeoCipCc(ip)
                             : FetchGeoIpWhoIs(ip);
                if (string.IsNullOrEmpty(label)) continue;

                // 「美国 加利福尼亚州 · Vultr」这种才算完整（地点有省/州 + 有运营商）。
                if (IsGeoLabelRich(label)) return label;

                // 只拿到「俄罗斯」这种残缺值时先记下，继续问下一家 —— 有的源对某些国家
                // 只给国名，换一家往往能补齐省与注册主体（2026-11-23 实测）。
                if (best == null) best = label;
            }
            return best;
        }

        /// <summary>标签是否足够完整：地点段含空格（国名+省/州）且带「 · 运营商」。</summary>
        private static bool IsGeoLabelRich(string label)
        {
            int dot = label.IndexOf(" · ", StringComparison.Ordinal);
            if (dot <= 0) return false;
            return label.Substring(0, dot).IndexOf(' ') > 0;
        }

        /// <summary>
        /// 公网 IP / 地区这类「必须反映当前出口」的请求，统一这样配：
        /// <para>
        /// <b>KeepAlive = false</b>（发 Connection: close）是关键（2026-11-16 实测）：
        /// 加速器「换节点」不改变本地代理端口，连接池里的旧 TCP 连接仍绑在**旧节点**的会话上，
        /// 复用它会一直返回上一个出口 IP —— 表现就是「换了节点、点了刷新，IP 还是老的，
        /// 只有重启程序才变」。每次新建连接才能真正走新节点。
        /// </para>
        /// 同时禁掉 HTTP 缓存（有的公共 IP 服务会被中间层缓存）。
        /// </summary>
        private static void ConfigureProbeRequest(HttpWebRequest req, bool bypassProxy)
        {
            req.Timeout = HttpTimeoutMs;
            req.ReadWriteTimeout = HttpTimeoutMs;
            req.UserAgent = "task_monitor";
            req.KeepAlive = false;          // ← 不复用连接，等价于 Connection: close
            req.Pipelined = false;
            req.Headers[HttpRequestHeader.CacheControl] = "no-cache";
            req.Headers[HttpRequestHeader.Pragma] = "no-cache";
            if (bypassProxy) req.Proxy = null;
        }

        /// <summary>
        /// 主源：太平洋电脑网。最快且直接给简体「省+市+运营商」：
        /// <c>{"ip":"...","pro":"&lt;省&gt;","city":"&lt;市&gt;","addr":"&lt;省&gt;&lt;市&gt; &lt;运营商&gt;"}</c>
        /// 注意返回 **GBK** 编码，必须按 936 解码，否则中文全乱。
        /// </summary>
        private string FetchGeoPconline(string ip)
        {
            try
            {
                string body = ReadTextOnce(
                    "https://whois.pconline.com.cn/ipJson.jsp?ip=" + Uri.EscapeDataString(ip) + "&json=true",
                    GeoTimeoutMs, bypassProxy: false,
                    r => _reqGeoInFlight = r,
                    System.Text.Encoding.GetEncoding(936));
                if (body == null) return null;

                if (!string.IsNullOrEmpty(JsonValue(body, "err"))) return null;
                string addr = JsonValue(body, "addr");     // 「<省><市> <运营商>」
                string pro = JsonValue(body, "pro");
                if (string.IsNullOrEmpty(addr))
                {
                    if (string.IsNullOrEmpty(pro)) return null;
                    addr = pro;                     // 只保留省，不拼市
                }
                // **只取到省，不取市**（2026-11-16 实测结论，注意：此处不记录具体地理位置）：
                // 对同一条宽带出口，多个公开库给出的"市"互不相同、且都与实际位置不符 ——
                // 原因是运营商 IP 池按地市共享、各库更新口径不同。市级结论不可靠，
                // 摆在界面上反而显得程序不准；而"省 + 运营商"在各库之间是一致的。
                int sp = addr.LastIndexOf(' ');
                string isp = sp > 0 ? addr.Substring(sp + 1).Trim() : null;
                string place = string.IsNullOrEmpty(pro) ? null : pro.Trim();
                if (string.IsNullOrEmpty(place))
                {
                    // pro 缺失时退回 addr 的地址段（同样丢掉“市”）
                    place = sp > 0 ? addr.Substring(0, sp).Trim() : addr.Trim();
                }
                if (string.IsNullOrEmpty(place)) return null;
                return ComposeGeoLabel(place, isp);
            }
            catch { return null; }
        }

        /// <summary>
        /// 拼「地区 · 运营商」。**国名只在国外时保留**：
        /// 国内 IP 显示「山东省 · 电信」就够了，前面加「中国」是噪音；
        /// 但走代理 / 加速器时出口可能是国外（实测 8.8.8.8 → 美国 加利福尼亚州），
        /// 这时必须带国名，否则「加利福尼亚州 · 谷歌公司」看不出在哪个国家。
        /// </summary>
        /// <summary>
        /// 「建请求 → 配置 → 登记在途 → 读正文」这一段，五个 Fetch* 原样写了五遍。
        /// 抽成一个方法，各处只保留「解析」的差异。
        ///
        /// <paramref name="register"/> 用于登记 <c>_reqXxxInFlight</c>（退出时 Abort）；
        /// 传 null 表示不登记。
        /// </summary>
        private string ReadTextOnce(string url, int timeoutMs, bool bypassProxy,
                                    Action<HttpWebRequest> register,
                                    System.Text.Encoding encoding = null,
                                    bool forceDirect = false)
        {
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create(url);
                ConfigureProbeRequest(req, bypassProxy);
                if (forceDirect) req.Proxy = null;   // v6 端点必须完全不经过代理（见 FetchPublicIpV6）
                if (timeoutMs > 0)
                {
                    req.Timeout = timeoutMs;
                    req.ReadWriteTimeout = timeoutMs;
                }
                register?.Invoke(req);
                using (var resp = req.GetResponse())
                using (var reader = encoding == null
                           ? new StreamReader(resp.GetResponseStream())
                           : new StreamReader(resp.GetResponseStream(), encoding))
                    return reader.ReadToEnd();
            }
            finally
            {
                // 调用方传进来的 register 已经把 req 存进 _reqXxxInFlight；
                // 这里把登记清掉（原来每个方法的 finally 各写一次）。
                register?.Invoke(null);
            }
        }

        private static string ComposeGeoLabel(string place, string isp)
        {
            if (string.IsNullOrEmpty(place)) return null;
            string p = place.Trim();
            // 港澳台必须保留「中国」前缀（中国 台湾 / 中国 香港 / 中国 澳门）；
            // 其余国内省份去掉国名（「中国 山东」→「山东」），国外则原样带国名。
            bool sarOrTw = p.StartsWith("中国 台湾", StringComparison.Ordinal)
                        || p.StartsWith("中国 香港", StringComparison.Ordinal)
                        || p.StartsWith("中国 澳门", StringComparison.Ordinal);
            if (!sarOrTw)
            {
                if (p.StartsWith("中国 ", StringComparison.Ordinal)) p = p.Substring(3);
                else if (p.Equals("中国", StringComparison.Ordinal)) p = "";
            }
            if (p.Length == 0) p = place.Trim();
            return string.IsNullOrEmpty(isp) ? p : p + " · " + isp;
        }

        /// <summary>末级兜底：ipwho.is（免 key、字段全；中文偏繁体，故排在最后）。</summary>
        private string FetchGeoIpWhoIs(string ip)
        {
            try
            {
                string body = ReadTextOnce(
                    "https://ipwho.is/" + Uri.EscapeDataString(ip) + "?lang=zh-CN",
                    GeoTimeoutMs, bypassProxy: false, r => _reqGeoInFlight = r);
                if (body == null) return null;
                if (body.IndexOf("\"success\":false", StringComparison.Ordinal) >= 0) return null;

                string country = JsonValue(body, "country");
                string region = JsonValue(body, "region");
                  // ipwho.is 的 zh-CN 是繁体（山東省 / 濟南），先转简体
                  region = ToSimplified(region);
                string place = ((country ?? "") + (string.IsNullOrEmpty(region) ? "" : " " + region)).Trim();
                if (place.Length == 0) return null;
                  // 顺手补运营商：isp 是英文（CHINANET / CHINA UNICOM…），映射成中文
                  string isp = MapIsp(JsonValue(body, "isp") ?? JsonValue(body, "org"));
                  return ComposeGeoLabel(place, isp);
            }
            catch { return null; }   // 在途登记已由 ReadTextOnce 的 finally 清除
        }

        // ipwho.is 的 zh-CN 输出是繁体；只覆盖省级与少数高频城市（穷举无意义）。
        private static readonly string[,] TraditionalToSimplified =
        {
            { "山東", "山东" }, { "廣東", "广东" }, { "江蘇", "江苏" }, { "陝西", "陕西" },
            { "遼寧", "辽宁" }, { "黑龍江", "黑龙江" }, { "內蒙古", "内蒙古" }, { "廣西", "广西" },
            { "貴州", "贵州" }, { "雲南", "云南" }, { "甘肅", "甘肃" }, { "寧夏", "宁夏" },
            { "重慶", "重庆" }, { "台灣", "台湾" }, { "澳門", "澳门" },
            { "濟南", "济南" }, { "青島", "青岛" }, { "鄭州", "郑州" }, { "長沙", "长沙" },
            { "武漢", "武汉" }, { "廈門", "厦门" }, { "貴陽", "贵阳" }, { "蘭州", "兰州" },
        };

        private static string ToSimplified(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            for (int i = 0; i < TraditionalToSimplified.GetLength(0); i++)
                if (s.IndexOf(TraditionalToSimplified[i, 0], StringComparison.Ordinal) >= 0)
                    s = s.Replace(TraditionalToSimplified[i, 0], TraditionalToSimplified[i, 1]);
            return s;
        }

        // 英文运营商 → 中文（只做高频词，未命中保留原文）。
        private static string MapIsp(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string u = raw.ToUpperInvariant();
            if (u.Contains("CHINANET") || u.Contains("CHINA TELECOM")) return "电信";
            if (u.Contains("UNICOM")) return "联通";
            if (u.Contains("CHINA MOBILE") || u.Contains("CMNET")) return "移动";
            if (u.Contains("CERNET")) return "教育网";
            if (u.Contains("BROADNET")) return "宽带通";
            if (u.Contains("ALIBABA") || u.Contains("TENCENT") || u.Contains("HUAWEI CLOUD")) return "云厂商";
            return raw.Trim();
        }

        /// <summary>从极简 JSON 里取一个字符串字段（不引 JSON 库，够用即可）。</summary>
        private static string JsonValue(string body, string key)
        {
            int i = body.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return null;
            int colon = body.IndexOf(':', i);
            if (colon < 0) return null;
            int q1 = body.IndexOf('"', colon);
            if (q1 < 0) return null;
            int q2 = body.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            return body.Substring(q1 + 1, q2 - q1 - 1).Trim();
        }

        private string FetchGeoCipCc(string ip)
        {
            try
            {
                // 原手工设 Timeout 漏了 KeepAlive=false；改走统一入口后
                // 与 Pconline / IpWhoIs 同构（内含 KeepAlive=false / Pipelined=false / no-cache）。
                string body = ReadTextOnce("https://cip.cc/" + Uri.EscapeDataString(ip),
                                           GeoTimeoutMs, bypassProxy: false, r => _reqGeoInFlight = r);
                if (body == null) return null;

                string addr = ExtractField(body, "地址");
                string isp = ExtractField(body, "运营商");
                // 「国家 省 [市]」→ 只保留国家 + 省：市级在国内外都不可靠（见下方说明）
                if (addr != null)
                {
                    string[] parts = addr.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    addr = parts.Length >= 2 ? parts[0] + " " + parts[1]
                         : parts.Length == 1 ? parts[0] : null;
                }
                if (string.IsNullOrWhiteSpace(addr)) return null;
                addr = addr.Trim();
                isp = isp == null ? null : isp.Trim();
                // 与其他源共用同一套「国名策略」，避免同一 IP 因源不同显示不一致
                return ComposeGeoLabel(addr, string.IsNullOrWhiteSpace(isp) ? null : isp);
            }
            catch { return null; }   // 在途登记已由 ReadTextOnce 的 finally 清除
        }

        // 从「键 : 值」里取值：cip.cc 用制表符分隔，冒号两侧空格数量不固定。
        private static string ExtractField(string body, string key)
        {
            string[] lines = body.Split('\n');
            foreach (string line in lines)
            {
                int i = line.IndexOf(key, StringComparison.Ordinal);
                if (i < 0) continue;
                int colon = line.IndexOf(':', i + key.Length);
                if (colon < 0) continue;
                return line.Substring(colon + 1).Trim();
            }
            return null;
        }

        // First endpoint that answers with an IPv4 literal wins; null when all fail. Never throws.
        private string FetchPublicIp(bool viaProxy)
        {
            string[] list = viaProxy ? PublicIpEndpointsProxied : PublicIpEndpointsDirect;
            // 经代理时**轮换起点**：把请求摊到多个服务上（每个约 1/N），
            // 既减轻单一免费服务的压力，也避免某一家把我们限流后就一直失败（2026-11-17）。
            // 直连列表只有 3~4 个且顺序有意义（快的在前），不做轮换。
            int start = viaProxy ? (_proxiedStart++ & int.MaxValue) % list.Length : 0;
            int epoch = _adapterEpoch;
            for (int k = 0; k < list.Length; k++)
            {
                // 退出时不再新建请求，避免 Join 超时；断网/换卡（epoch 变）同样立刻停手。
                if (_stopping || epoch != _adapterEpoch) return null;
                string endpoint = list[(start + k) % list.Length];
                try
                {
                    string body = ReadTextOnce(endpoint, 0, bypassProxy: false, r => _reqV4InFlight = r);
                    if (body == null) continue;
                    // The body is the bare address — validate it anyway rather than trust it.
                    var m = Regex.Match(body, @"\d{1,3}(?:\.\d{1,3}){3}");
                    if (m.Success && IPAddress.TryParse(m.Value, out _)) return m.Value;
                }
                catch { /* try the next endpoint */ }
            }
            return null;
        }

        // First endpoint that answers with an IPv6 literal wins; null when all fail. Unlike
        // the v4 path the whole (trimmed) body must BE the address — a regex can't
        // distinguish a v6 literal from surrounding hex-ish text reliably. Never throws.
        private string FetchPublicIpV6()
        {
            int epoch = _adapterEpoch;
            foreach (string endpoint in PublicIpV6Endpoints)
            {
                if (_stopping || epoch != _adapterEpoch) return null;   // 断网/换卡/退出：不再试下一个端点
                try
                {
                    // v6 查询必须绕开系统代理：HTTP 代理只转发 v4（CONNECT 到 v4 的域名），
                    // 走代理时 v6 端点必然失败 —— 而失败时 _publicIpV6 会保留旧值，
                    // 表现为「公网 IPv6 一直是那个地址，从不更新」。直连 v6 才是它的真实归属。
                    string body = ReadTextOnce(endpoint, 0, bypassProxy: false,
                                               r => _reqV6InFlight = r, forceDirect: true);
                    if (body == null) continue;
                    body = body.Trim();
                    if (IPAddress.TryParse(body, out IPAddress addr)
                        && addr.AddressFamily == AddressFamily.InterNetworkV6)
                        return addr.ToString();   // canonical (compressed) form
                }
                catch { /* try the next endpoint */ }
            }
            return null;
        }

        // DOT11_PHY_TYPE → the marketing name (7=n, 8=ac, 10=ax, 11=be). 802.11ax over 6 GHz
        // is "Wi-Fi 6E" — indistinguishable from the PHY type alone, so it shows Wi-Fi 6.
        private static string PhyTypeToString(int phyType)
        {
            switch (phyType)
            {
                case 7: return "Wi-Fi 4 (802.11n)";    // dot11_phy_type_ht
                case 8: return "Wi-Fi 5 (802.11ac)";   // dot11_phy_type_vht
                case 10: return "Wi-Fi 6 (802.11ax)";  // dot11_phy_type_he
                case 11: return "Wi-Fi 7 (802.11be)";  // dot11_phy_type_eht
                case 9: return "802.11ad";             // dot11_phy_type_dmg
                case 4: return "802.11a";              // dot11_phy_type_ofdm
                case 5: return "802.11b";              // dot11_phy_type_hrdsss
                case 6: return "802.11g";              // dot11_phy_type_erp
                default: return "802.11";
            }
        }

        private static string BandToString(uint khz)
        {
            if (khz == 0) return null;
            if (khz < 3_000_000) return "2.4 GHz";
            if (khz < 5_925_000) return "5 GHz";
            return "6 GHz";
        }
    }
}
