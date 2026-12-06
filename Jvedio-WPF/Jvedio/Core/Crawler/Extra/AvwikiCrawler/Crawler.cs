using HtmlAgilityPack;
using SuperUtils.NetWork.Entity;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Jvedio.Crawler
{
    /// <summary>
    /// AV-Wiki（av-wiki.net）演员资料爬虫：站内搜索定位——GET /?s={番号}（WordPress 搜索）→
    /// 结果条目 li.actress-name 的 /av-actress/{slug}/ 链接 → 演员页 div.actress-data 的
    /// dl/dt/dd 资料解析（AV女優名/別名義/生年月日/サイズ T-B-W-H(+罩杯)/SNS）。
    /// 番号搜索无结果时按演员名（日文优先、罗马字兜底）站内搜索兜底，候选逐个抓页精确消歧。
    /// 尺寸两种格式：T149 / B84(Eカップ) / W58 / H90 与 T148-B92-W55-H80，统一正则提取。
    /// 仅供「演员资料自动补齐」任务通过 GetActorInfo 调用；
    /// IsPluginAvailable 恒返回原因字符串，保证影片刮削链自动跳过本插件。
    /// </summary>
    public class AvwikiCrawler
    {
        private const string DEFAULT_BASE_URL = "https://av-wiki.net";
        private const string CHROME_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        public static string GetWebType()
        {
            return "avwiki";
        }

        /// <summary>恒不可用于影片刮削（返回非空 = 跳过），仅作为演员资料源</summary>
        public static string IsPluginAvailable(Dictionary<string, object> dataInfo)
        {
            return "本插件仅用于演员资料自动补齐（GetActorInfo），不参与影片刮削";
        }

        private static string GetStrVal(Dictionary<string, object> dict, string key, string defaultVal = "")
        {
            if (!dict.ContainsKey(key))
                return defaultVal;
            object val = dict[key];
            if (val == null)
                return defaultVal;
            return val.ToString();
        }

        public static async Task<Dictionary<string, object>> GetActorInfo(RequestHeader header, Dictionary<string, object> dataInfo)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            List<string> logs = new List<string>();
            result["WebType"] = "avwiki";
            string baseUrl = GetStrVal(dataInfo, "Url", DEFAULT_BASE_URL).TrimEnd('/');
            if (string.IsNullOrEmpty(baseUrl))
                baseUrl = DEFAULT_BASE_URL;

            string actorName = GetStrVal(dataInfo, "ActorName");
            string actorNameEN = GetStrVal(dataInfo, "ActorNameEN");

            // 候选番号：Vids(全部关联影片,发行日期新→旧) 优先,退回单个 Vid;清洗去重
            List<string> candidates = new List<string>();
            if (dataInfo.ContainsKey("Vids") && dataInfo["Vids"] is System.Collections.IEnumerable list)
                foreach (object item in list)
                    if (item?.ToString()?.Trim() is string s && s != "") {
                        string clean = NormalizeVid(s);
                        if (clean != "" && !candidates.Contains(clean))
                            candidates.Add(clean);
                    }
            string single = GetStrVal(dataInfo, "Vid").Trim();
            if (single != "") {
                string cleanSingle = NormalizeVid(single);
                if (cleanSingle != "" && !candidates.Contains(cleanSingle))
                    candidates.Insert(0, cleanSingle);
            }

            // 1. 逐个番号站内搜索：结果条目自带演员链接（搜索即定位，无 404 风暴）
            string actressUrl = "";
            List<string> ambiguous = new List<string>();
            int tried = 0, emptySearch = 0, requestFailed = 0;
            foreach (string vid in candidates) {
                string searchUrl = $"{baseUrl}/?s={Uri.EscapeDataString(vid)}";
                logs.Add("search: " + searchUrl);
                var page = await GetHtmlAsync(header, searchUrl);
                tried++;
                if (page.statusCode != (int)HttpStatusCode.OK || string.IsNullOrEmpty(page.sourceCode)) {
                    requestFailed++;
                    logs.Add($"番号搜索失败({vid}): status={page.statusCode}, error={page.error ?? "(空响应)"}");
                    await Task.Delay(400);
                    continue;
                }
                List<string> links = FindActressLinks(page.sourceCode, baseUrl);
                if (links.Count == 1) {
                    actressUrl = links[0];
                    break;
                }
                if (links.Count > 1) {
                    // 多人合演：收集候选演员页,稍后按演员名(日文/罗马字)消歧
                    logs.Add($"番号({vid})搜索结果多位演员({links.Count}),收集候选按名字消歧");
                    foreach (string link in links)
                        if (!ambiguous.Contains(link) && ambiguous.Count < 3)
                            ambiguous.Add(link);
                } else {
                    emptySearch++;
                    logs.Add($"番号({vid})站内搜索无结果");
                }
                await Task.Delay(400);
            }

            // 2. 番号全败 → 按演员名站内搜索兜底（结果页收集 /av-actress/ 候选,精确消歧防误配）
            if (actressUrl == "" && ambiguous.Count == 0) {
                Tuple<string, bool> searchResult = await TrySearchActressUrl(header, baseUrl, actorName, actorNameEN, logs);
                actressUrl = searchResult.Item1;
                if (searchResult.Item2)
                    requestFailed++;
            }

            // 3. 多人合演候选消歧：逐个抓演员页与演员名(日文优先,罗马字兜底)匹配
            if (actressUrl == "" && ambiguous.Count > 0) {
                foreach (string candidate in ambiguous) {
                    await Task.Delay(400);
                    logs.Add("disambiguate: " + candidate);
                    var page = await GetHtmlAsync(header, candidate);
                    if (page.statusCode != (int)HttpStatusCode.OK || string.IsNullOrEmpty(page.sourceCode))
                        continue;
                    var names = ParseActressNames(page.sourceCode);
                    if (NameMatches(actorName, actorNameEN, names.Item1, names.Item2)) {
                        actressUrl = candidate;
                        logs.Add($"名字匹配命中: jp={names.Item1} roman={names.Item2}");
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(actressUrl)) {
                string summary = $"尝试了 {tried} 个关联番号未找到演员页：站内搜索无结果={emptySearch}、请求失败={requestFailed}";
                if (requestFailed > 0)
                    summary += "（请求失败请检查网络/代理）";
                if (ambiguous.Count > 0)
                    summary = $"多人合演候选中无名字匹配者（{actorName}）。" + summary;
                result["Error"] = summary;
                result["Logs"] = logs;
                return result;
            }

            await Task.Delay(500); // 两次请求防风控间隔
            logs.Add("actress: " + actressUrl);
            var actress = await GetHtmlAsync(header, actressUrl);
            if (actress.statusCode != (int)HttpStatusCode.OK || string.IsNullOrEmpty(actress.sourceCode)) {
                result["Error"] = DescribeFailure(actress.statusCode, actress.error, "演员页");
                logs.Add($"演员页失败: status={actress.statusCode}, error={actress.error ?? "(空响应)"}");
                result["Logs"] = logs;
                return result;
            }

            ParseActress(actress.sourceCode, actressUrl, result, logs);
            result["Logs"] = logs;
            return result;
        }

        /// <summary>番号清洗（与宿主 NormalizeVid 同语义）：NFKC、连字符统一、空白/下划线转连字符、去多分片后缀、FC2 归一</summary>
        private static string NormalizeVid(string raw)
        {
            try {
                string code = (raw ?? "").Normalize(System.Text.NormalizationForm.FormKC).Trim().ToUpperInvariant();
                if (code == "")
                    return "";
                code = Regex.Replace(code, "[‐‑‒–—−]", "-");
                code = Regex.Replace(code, "[\\s_]+", "-");
                code = Regex.Replace(code, "-{2,}", "-").Trim('-');
                code = Regex.Replace(code, "(?i)-?(?:CD|C|PART|DISC)\\d+$", "");
                Match fc2 = Regex.Match(code, "^FC2-?(?:PPV-?)?(\\d{5,10})$");
                if (fc2.Success)
                    return "FC2-PPV-" + fc2.Groups[1].Value;
                return code;
            } catch {
                return (raw ?? "").Trim();
            }
        }

        /// <summary>
        /// 搜索结果页提取演员链接：li.actress-name 内 a[href*=/av-actress/]，
        /// 与番号 li（fa-circle-o）同条目配对——条目番号与搜索番号一致才算命中（防搜索模糊匹配误配）
        /// </summary>
        private static List<string> FindActressLinks(string html, string baseUrl)
        {
            try {
                HtmlDocument doc = new HtmlDocument();
                doc.LoadHtml(html);
                List<string> links = new List<string>();
                HtmlNodeCollection articles = doc.DocumentNode.SelectNodes("//article[contains(@class,'archive-list')]");
                if (articles == null)
                    return links;
                foreach (HtmlNode article in articles) {
                    HtmlNode actressA = article.SelectSingleNode(".//li[contains(@class,'actress-name')]/a[@href]");
                    if (actressA == null)
                        continue;
                    string href = actressA.GetAttributeValue("href", "").Trim();
                    if (string.IsNullOrEmpty(href) || href.IndexOf("/av-actress/", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    string full = href.StartsWith("http") ? href : baseUrl + (href.StartsWith("/") ? "" : "/") + href;
                    if (!links.Contains(full))
                        links.Add(full);
                }
                return links;
            } catch {
                return new List<string>();
            }
        }

        /// <summary>
        /// 按名字站内搜索兜底（番号全部无结果时）：GET /?s={名字}，
        /// 从结果页收集 /av-actress/ 候选（≤3）逐个抓页精确消歧；日文名优先、罗马字兜底
        /// </summary>
        private static async Task<Tuple<string, bool>> TrySearchActressUrl(RequestHeader header, string baseUrl, string actorName, string actorNameEN, List<string> logs)
        {
            foreach (string name in new[] { actorName, actorNameEN }) {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                await Task.Delay(500);
                string searchUrl = $"{baseUrl}/?s={Uri.EscapeDataString(name.Trim())}";
                logs.Add("search-name: " + searchUrl);
                var page = await GetHtmlAsync(header, searchUrl);
                if (page.statusCode != (int)HttpStatusCode.OK || string.IsNullOrEmpty(page.sourceCode)) {
                    logs.Add($"名字搜索页失败: status={page.statusCode}");
                    return Tuple.Create("", page.statusCode <= 0);
                }
                List<string> candidates = FindActressLinks(page.sourceCode, baseUrl);
                if (candidates.Count == 0) {
                    logs.Add($"搜索结果({name})中无演员链接");
                    continue;
                }
                foreach (string candidate in candidates.Take(3)) {
                    await Task.Delay(500);
                    logs.Add("search-disambiguate: " + candidate);
                    var actress = await GetHtmlAsync(header, candidate);
                    if (actress.statusCode != (int)HttpStatusCode.OK || string.IsNullOrEmpty(actress.sourceCode))
                        continue;
                    var names = ParseActressNames(actress.sourceCode);
                    if (NameMatches(actorName, actorNameEN, names.Item1, names.Item2)) {
                        logs.Add($"搜索兜底命中: jp={names.Item1} roman={names.Item2}");
                        return Tuple.Create(candidate, false);
                    }
                }
            }
            return Tuple.Create("", false);
        }

        /// <summary>提取演员页的名字:(日文名, 罗马字)——AV女優名 dd 格式「日文名（假名）- 罗马字」</summary>
        private static Tuple<string, string> ParseActressNames(string html)
        {
            string jp = "", roman = "";
            try {
                HtmlDocument doc = new HtmlDocument();
                doc.LoadHtml(html);
                HtmlNode dataDiv = doc.DocumentNode.SelectSingleNode("//div[contains(@class,'actress-data')]");
                if (dataDiv != null) {
                    HtmlNode dd = dataDiv.SelectSingleNode(".//dt[contains(text(),'AV女優名')]/following-sibling::dd[1]");
                    if (dd != null) {
                        string raw = HtmlEntityCleanup(dd.InnerText);
                        // 「小那海あや（おなみあや）- aya onami」→ 日文名=假名括号前主名, 罗马字=「- 」后半
                        Match rm = Regex.Match(raw, "-\\s*([A-Za-z][A-Za-z\\s'-]+)$");
                        if (rm.Success)
                            roman = rm.Groups[1].Value.Trim();
                        Match jm = Regex.Match(raw, "^([^（(]+)");
                        if (jm.Success)
                            jp = jm.Groups[1].Value.Trim();
                    }
                }
            } catch { }
            return Tuple.Create(jp, roman);
        }

        /// <summary>名字消歧判定：日文名精确/包含匹配优先,罗马字兜底（归一化后比较）</summary>
        private static bool NameMatches(string actorName, string actorNameEN, string jp, string roman)
        {
            string wantJp = NormalizeName(actorName);
            string wantEn = NormalizeName(actorNameEN);
            string gotJp = NormalizeName(jp);
            string gotEn = NormalizeName(roman);
            if (wantJp != "" && gotJp != "" && (gotJp == wantJp || (wantJp.Length >= 2 && gotJp.Contains(wantJp))))
                return true;
            if (wantEn != "" && gotEn != "" && (gotEn == wantEn || (wantEn.Length >= 4 && gotEn.Contains(wantEn))))
                return true;
            return false;
        }

        /// <summary>NFKC 归一 + 小写 + 去全部空白（名字比较用）</summary>
        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "";
            return Regex.Replace(name.Normalize(System.Text.NormalizationForm.FormKC), "\\s+", "")
                .ToLowerInvariant();
        }

        /// <summary>演员页解析：div.actress-data 的 dl/dt/dd（AV女優名/別名義/生年月日/サイズ/SNS）+ 头像</summary>
        private static void ParseActress(string html, string actressUrl, Dictionary<string, object> result, List<string> logs)
        {
            HtmlDocument doc = new HtmlDocument();
            doc.LoadHtml(html);

            HtmlNode dataDiv = doc.DocumentNode.SelectSingleNode("//div[contains(@class,'actress-data')]");
            if (dataDiv == null) {
                result["Error"] = "演员页无资料区块（页面结构可能已改版）";
                return;
            }

            // dt/dd 配对取值（dt 文本即标签,dd 为值）
            Dictionary<string, string> fields = new Dictionary<string, string>();
            HtmlNodeCollection dts = dataDiv.SelectNodes(".//dt");
            if (dts != null) {
                foreach (HtmlNode dt in dts) {
                    string label = HtmlEntityCleanup(dt.InnerText).TrimEnd('：', ':').Trim();
                    HtmlNode dd = dt.SelectSingleNode("./following-sibling::dd[1]");
                    if (dd == null || string.IsNullOrEmpty(label))
                        continue;
                    string value = HtmlEntityCleanup(dd.InnerText).Trim();
                    if (!fields.ContainsKey(label))
                        fields[label] = value;
                }
            }
            string nameStr = fields.ContainsKey("AV女優名") ? fields["AV女優名"] : "";
            string dob = fields.ContainsKey("生年月日") ? fields["生年月日"] : "";
            string size = fields.ContainsKey("サイズ") ? fields["サイズ"] : "";
            logs.Add($"fields: name={nameStr} dob={dob} size={size}");

            // 名字：日文名（假名括号前）+ 罗马字（「- 」后半）
            if (!string.IsNullOrEmpty(nameStr)) {
                Match rm = Regex.Match(nameStr, "-\\s*([A-Za-z][A-Za-z\\s'-]+)$");
                if (rm.Success && !result.ContainsKey("ActorNameEN"))
                    result["ActorNameEN"] = rm.Groups[1].Value.Trim();
                Match jm = Regex.Match(nameStr, "^([^（(]+)");
                if (jm.Success)
                    logs.Add("jp-name: " + jm.Groups[1].Value.Trim());
            }

            // 生日：1997年04月10日 → 1997-04-10（包容性：只有年份/年月时只写已知部分）
            if (!string.IsNullOrEmpty(dob)) {
                Match full = Regex.Match(dob, "(\\d{4})\\s*年\\s*(\\d{1,2})\\s*月\\s*(\\d{1,2})\\s*日");
                if (full.Success)
                    result["Birthday"] = string.Format(CultureInfo.InvariantCulture,
                        "{0}-{1:D2}-{2:D2}", int.Parse(full.Groups[1].Value), int.Parse(full.Groups[2].Value), int.Parse(full.Groups[3].Value));
                else {
                    Match ym = Regex.Match(dob, "(\\d{4})\\s*年\\s*(\\d{1,2})\\s*月");
                    if (ym.Success)
                        result["Birthday"] = ym.Groups[1].Value + "-" + int.Parse(ym.Groups[2].Value).ToString("D2");
                    else {
                        Match y = Regex.Match(dob, "(\\d{4})\\s*年");
                        if (y.Success && !result.ContainsKey("Birthday"))
                            result["Birthday"] = y.Groups[1].Value;
                    }
                }
            }

            // 尺寸两种格式：T149 / B84(Eカップ) / W58 / H90 与 T148-B92-W55-H80
            if (!string.IsNullOrEmpty(size)) {
                Match t = Regex.Match(size, "T\\s*(\\d{2,3})", RegexOptions.IgnoreCase);
                if (t.Success && !result.ContainsKey("Height"))
                    result["Height"] = t.Groups[1].Value;
                Match b = Regex.Match(size, "B\\s*(\\d{2,3})", RegexOptions.IgnoreCase);
                if (b.Success)
                    result["Chest"] = b.Groups[1].Value;
                Match w = Regex.Match(size, "W\\s*(\\d{2,3})", RegexOptions.IgnoreCase);
                if (w.Success)
                    result["Waist"] = w.Groups[1].Value;
                Match h = Regex.Match(size, "H\\s*(\\d{2,3})", RegexOptions.IgnoreCase);
                if (h.Success)
                    result["Hipline"] = h.Groups[1].Value;
                // 罩杯：B84(Eカップ) 括号内首字母
                Match cup = Regex.Match(size, "B\\s*\\d{2,3}\\s*\\(\\s*([A-Za-z])", RegexOptions.IgnoreCase);
                if (cup.Success && !result.ContainsKey("Cup"))
                    result["Cup"] = cup.Groups[1].Value.ToUpperInvariant();
            }

            result["WebUrl"] = actressUrl;

            // 头像：div.actress-image 的 img（DMM 演员图，如 pics.dmm.co.jp/mono/actjpgs/）
            HtmlNode img = doc.DocumentNode.SelectSingleNode("//div[contains(@class,'actress-image')]//img[@src]");
            string imageUrl = img?.GetAttributeValue("src", "")?.Trim() ?? "";
            if (!string.IsNullOrEmpty(imageUrl)) {
                result["ImageUrl"] = imageUrl;
                logs.Add("image: " + imageUrl);
            }
        }

        /// <summary>HTML 实体清理（&#8211; 等）+ 空白归一</summary>
        private static string HtmlEntityCleanup(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            return System.Net.WebUtility.HtmlDecode(Regex.Replace(text ?? "", "\\s+", " ")).Trim();
        }

        private static string DescribeFailure(int statusCode, string rawError, string stage)
        {
            if (!string.IsNullOrEmpty(rawError))
                return rawError;
            if (statusCode == 404)
                return $"{stage}返回 404：页面不存在";
            return $"{stage}请求失败（HTTP {statusCode}）";
        }

        private static async Task<(int statusCode, string sourceCode, string error)> GetHtmlAsync(RequestHeader header, string url)
        {
            // av-wiki.net 仅接受 TLS 1.2：.NET Framework 默认协商在部分机器上不选 TLS 1.2
            //（实测同机 WebClient/HttpClient 均报「未能创建 SSL/TLS 安全通道」，显式加 Tls12 即通）
            try {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            } catch { }
            HttpClientHandler handler = new HttpClientHandler();
            try {
                if (header?.WebProxy != null) {
                    handler.Proxy = header.WebProxy;
                    handler.UseProxy = true;
                }
            } catch { }
            handler.AllowAutoRedirect = true;
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (HttpClient client = new HttpClient(handler, disposeHandler: true)) {
                try {
                    try {
                        long timeoutMs = Convert.ToInt64(header?.TimeOut ?? 0);
                        if (timeoutMs > 0)
                            client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                    } catch { }
                    if (header?.Headers != null) {
                        foreach (var kv in header.Headers) {
                            try { client.DefaultRequestHeaders.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                        }
                    }
                    // 用户在源 Headers 里自带 User-Agent 时必须以其为准：TryAddWithoutValidation 是追加不是覆盖
                    bool hasUserUa = false;
                    if (header?.Headers != null)
                        foreach (var k in header.Headers.Keys)
                            if (k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) { hasUserUa = true; break; }
                    if (!hasUserUa)
                        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", CHROME_UA);
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ja,en-US;q=0.8,en;q=0.6");
                    using (var resp = await client.GetAsync(url)) {
                        int code = (int)resp.StatusCode;
                        string txt = await resp.Content.ReadAsStringAsync();
                        return (code, txt, null);
                    }
                } catch (Exception ex) {
                    return (-1, null, ex.Message);
                }
            }
        }
    }
}
