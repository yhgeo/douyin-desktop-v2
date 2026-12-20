using System.Text;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DouyinDesktop.Core.Models;
using DouyinDesktop.Core.Signing;

namespace DouyinDesktop.Core.Api;

public sealed record FeedResult(
    IReadOnlyList<Aweme> Items, bool Success, string Message, long ElapsedMs)
{
    public static FeedResult Fail(string message, long elapsedMs = 0)
        => new(Array.Empty<Aweme>(), false, message, elapsedMs);
}

/// <summary>
/// 带游标的分页结果（喜欢 / 收藏用）。
/// 这两个接口的游标不是页码：喜欢给的是毫秒时间戳 <c>max_cursor</c>，
/// 收藏给的是整数 <c>cursor</c>，**都必须从响应里取**，不能自己算。
/// </summary>
public sealed record PagedResult(
    IReadOnlyList<Aweme> Items, bool Success, string Message,
    long ElapsedMs, string NextCursor, bool HasMore)
{
    public static PagedResult Fail(string message, long elapsedMs = 0)
        => new(Array.Empty<Aweme>(), false, message, elapsedMs, "", false);
}

public sealed record StreamProbe(
    bool Ok, int StatusCode, string ContentType, long ElapsedMs, string FinalHost, string Detail);

/// <summary>
/// 抖音 Web 接口客户端。游客态，不需要登录。
///
/// 关键约定（都是实测出来的，别随手改）：
///   · play_addr.url_list 是加密 hex，**不要解密**，只用 play_addr.uri 换播放入口
///   · 推荐流的 aweme_list 是空的，真实数据在 cards[].aweme，且是 JSON 字符串要二次解析
///   · msToken 可以是空串，服务端不校验；能从 X-Ms-Token 响应头捡到就捡
///   · 请求头 Referer 必须是 www.douyin.com，播放地址同理
/// </summary>
public sealed class DouyinClient : IDisposable
{
    private const string FeedEndpoint = "https://www.douyin.com/aweme/v1/web/module/feed/";
    private const string PlayEndpoint = "https://www.douyin.com/aweme/v1/play/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _http;
    private readonly DeviceProfile _profile;
    private readonly ABogus _signer;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private DouyinSession? _session;
    private int _refreshIndex = 1;

    /// <summary>诊断用：每次请求的简要记录（失败时界面能显示原因）。</summary>
    public event Action<string>? Log;

    public DeviceProfile Profile => _profile;
    public DouyinSession? Session => _session;

    private DouyinClient(HttpClient http, DeviceProfile profile)
    {
        _http = http;
        _profile = profile;
        _signer = new ABogus(@fixed: false, userAgent: profile.UserAgent);
    }

    public static DouyinClient Create(DeviceProfile? profile = null)
    {
        profile ??= new DeviceProfile();
        var handler = new HttpClientHandler
        {
            UseCookies = false,      // Cookie 头手动拼，便于和签名输入保持一致
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        return new DouyinClient(http, profile);
    }

    // ================= 凭据 =================

    /// <summary>确保有可用凭据：先读磁盘缓存，没有再走网络注册。</summary>
    public async Task<DouyinSession> EnsureSessionAsync(
        bool forceRefresh = false, CancellationToken ct = default)
    {
        await _sessionGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _session is { IsComplete: true, IsStale: false })
                return _session;

            if (!forceRefresh)
            {
                var cached = DouyinSession.Load();
                if (cached is not null)
                {
                    _session = cached;
                    Log?.Invoke($"凭据来自缓存（{cached.CreatedAt:MM-dd HH:mm}）");
                    return cached;
                }
            }

            var sw = Stopwatch.StartNew();
            var previous = _session ?? DouyinSession.Load();
            _session = await DouyinSession.CreateAsync(_http, _profile, ct);
            sw.Stop();

            // 刷新凭据只该换 ttwid / msToken 这些游客材料，
            // **不能把登录态和设备标识弄丢**——之前这里直接新建会话，
            // 于是推荐流失败一次重试就变成游客流，评论/主页也开始返回空。
            //
            // 注意：对**已登录**的会话，这一步实际上把新注册的 ttwid/s_v_web_id
            // 又换回了旧值（设备身份必须和 Cookie 一致，不能随机换）。
            // 所以 forceRefresh 对登录用户的效果≈只递增了一次 refresh_index，
            // 重试仍可能靠这个参数拿到不同的一批内容。
            if (previous is { IsLoggedIn: true })
            {
                _session.LoginCookies = previous.LoginCookies;
                _session.Uifid = previous.Uifid;
                _session.Ttwid = previous.EffectiveTtwid;
                _session.SvWebId = previous.EffectiveSvWebId;
                _session.MsToken = previous.MsToken;
            }

            _session.Save();
            Log?.Invoke(_session.IsComplete
                ? $"凭据已注册（{sw.ElapsedMilliseconds}ms）"
                : $"凭据注册失败（{sw.ElapsedMilliseconds}ms），尝试裸跑");
            return _session;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    // ================= 推荐流 =================


    /// <summary>
    /// 拉一批推荐。presentedIds 传已展示过的 id，让服务端避开重复。
    /// 空结果会自动刷一次凭据重试——多数是风控挡了。
    /// </summary>
    public async Task<FeedResult> GetFeedAsync(
        int count = 10, IEnumerable<string>? presentedIds = null, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        // 带最近 150 个。原来只带 50 个：刷过几百条之后，服务端不知道前面那些都看过了，
        // 于是反复推同一批热门——用户看到的就是"刷新后全是重复"。
        // 150 个 id 约 3000 字符，还在服务端能接受的长度内（再长容易被拒）。
        string presented = presentedIds is null
            ? ""
            : string.Join(",", presentedIds.TakeLast(150));
        var result = await FetchFeedOnceAsync(session, count, presented, ct);
        if (result.Success) return result;

        Log?.Invoke("首次失败，刷新凭据重试：" + result.Message);
        session = await EnsureSessionAsync(forceRefresh: true, ct: ct);
        return await FetchFeedOnceAsync(session, count, presented, ct);
    }

    private async Task<FeedResult> FetchFeedOnceAsync(
        DouyinSession session, int count, string presentedIds, CancellationToken ct)
    {
        int refreshIndex = _refreshIndex++;
        var ps = _profile.FeedParams(count, presentedIds, session.MsToken, refreshIndex,
            session.EffectiveUifid);
        string query = UrlCodec.ToQuery(ps);

        // 签名算的是原始 query；a_bogus 和指纹参数追加在签名之后
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"{FeedEndpoint}?{query}&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return FeedResult.Fail($"HTTP {(int)resp.StatusCode}，{body.Length} 字节", sw.ElapsedMilliseconds);

            var items = ParseFeed(body);
            if (items.Count == 0)
            {
                string snippet = body.Length > 160 ? body[..160].Replace('\n', ' ') + "…" : body;
                return FeedResult.Fail($"响应里没有视频（{body.Length} 字节）：{snippet}", sw.ElapsedMilliseconds);
            }

            Log?.Invoke($"推荐流 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new FeedResult(items, true, "", sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return FeedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    private void PickUpTokens(HttpResponseMessage resp, DouyinSession session)
    {
        if (resp.Headers.TryGetValues("X-Ms-Token", out var mt))
        {
            string? token = mt.FirstOrDefault();
            if (!string.IsNullOrEmpty(token) && token != session.MsToken)
            {
                session.MsToken = token;
                session.Save();
            }
        }

        // Set-Cookie 里会下发 UIFID（webSign 签名要用），抓下来存住
        if (resp.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (string c in cookies)
            {
                int idx = c.IndexOf("UIFID=", StringComparison.Ordinal);
                if (idx < 0) continue;

                string tail = c[(idx + 6)..];
                int semi = tail.IndexOf(';');
                string value = semi > 0 ? tail[..semi] : tail;

                if (value.Length > 10 && value != session.Uifid)
                {
                    session.Uifid = value;
                    session.Save();
                    Log?.Invoke($"拿到 UIFID（{value.Length} 字符）");
                }
            }
        }
    }

    /// <summary>
    /// 解析单条作品 JSON。
    /// 单独公开是为了能逐条诊断——某个字段对不上时，能定位到具体是哪一条、
    /// 哪个字段，而不是整页丢掉只报"没有内容"。
    /// </summary>
    public static Aweme? ParseOne(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return null;
        return JsonSerializer.Deserialize<Aweme>(json, JsonOptions);
    }

    /// <summary>
    /// 解析作品列表。**两种结构都要认**：
    ///
    ///   · 推荐流：<c>cards[].aweme</c>，aweme 是**字符串**，要二次解析
    ///     （没有 aweme 字段的 card 是广告位/提示位，跳过）
    ///   · 喜欢 / 收藏 / tab 流：<c>aweme_list</c>，直接是对象数组
    ///
    /// 只认 cards 的话，喜欢/收藏会解析出 0 条，上层报"没有内容"——
    /// 但响应其实有 1.7 MB，看起来像接口坏了，其实是解析没覆盖（2026-10-26 踩过）。
    /// </summary>
    public static List<Aweme> ParseFeed(string json)
    {
        var list = new List<Aweme>();
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return list;

        try
        {
            using var doc = JsonDocument.Parse(json);

            // ---- 结构一：cards[].aweme（推荐流）----
            if (doc.RootElement.TryGetProperty("cards", out var cards)
                && cards.ValueKind == JsonValueKind.Array)
            {
                foreach (var card in cards.EnumerateArray())
                {
                    if (!card.TryGetProperty("aweme", out var aw)) continue;

                    string raw = aw.ValueKind == JsonValueKind.String
                        ? aw.GetString() ?? ""
                        : aw.GetRawText();
                    if (raw.Length < 10) continue;

                    var item = JsonSerializer.Deserialize<Aweme>(raw, JsonOptions);
                    if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
                }
            }

            // ---- 结构二：aweme_list（喜欢 / 收藏 / tab 流）----
            // 元素可能是**对象**，也可能是**JSON 字符串**——收藏接口给的就是字符串，
            // 只处理对象的话会解析出 0 条（响应 1.7 MB 却报"没有内容"）。
            if (list.Count == 0
                && doc.RootElement.TryGetProperty("aweme_list", out var al)
                && al.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in al.EnumerateArray())
                {
                    string raw = a.ValueKind switch
                    {
                        JsonValueKind.String => a.GetString() ?? "",
                        JsonValueKind.Object => a.GetRawText(),
                        _ => "",
                    };
                    if (raw.Length < 10) continue;

                    // **单条失败只跳过这一条**：以前整个循环共用一个 try，
                    // 收藏里只要有一条字段对不上，整页 10 条全丢，报"没有内容"。
                    try
                    {
                        var item = JsonSerializer.Deserialize<Aweme>(raw, JsonOptions);
                        if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
                    }
                    catch (JsonException) { }
                }
            }
        }
        catch (JsonException)
        {
            // 结构变了就返回空，由上层报"没拿到视频"
        }
        return list;
    }

    // ================= 首页 tab 流（实验） =================

    /// <summary>
    /// 网页版首页"推荐"tab 用的接口。module/feed 实测只推视频（58 条 0 图集），
    /// 试试这个能不能拿到图文。
    /// </summary>
    public async Task<FeedResult> GetTabFeedAsync(int count = 20, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);
        string bv = _profile.BrowserVersion;

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("tag_id", ""),
            new("count", count.ToString()),
            new("refresh_index", "1"),
            new("refer_id", ""),
            new("refer_type", "10"),
            new("awemePcRecRawData", "{\"is_client\":false}"),
            new("Seo-Flag", "0"),
            new("install_time", _profile.InstallTime),
            new("pc_client_type", "1"),
            new("update_version_code", "170400"),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "100"),
            new("webid", _profile.EffectiveWebId),
            new("msToken", session.MsToken),
        };

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"https://www.douyin.com/aweme/v1/web/tab/feed/?{query}" +
                     $"&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return FeedResult.Fail($"HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);

            // tab 流的响应是 aweme_list（对象数组），不是推荐流的 cards[].aweme 字符串
            var items = ParseAwemeList(body);
            if (items.Count == 0)
            {
                string snippet = body.Length > 200 ? body[..200].Replace('\n', ' ') + "…" : body;
                return FeedResult.Fail($"tab 流没有内容：{snippet}", sw.ElapsedMilliseconds);
            }

            Log?.Invoke($"tab 流 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new FeedResult(items, true, "", sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return FeedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    // ================= 推荐流（滚动加载版，实验） =================

    /// <summary>
    /// 复现浏览器滚动加载用的那条推荐接口（参数和 module/feed 完全不同，
    /// 没有 module_id，多了 video_type_select / pull_type=2 / min_window 这些）。
    /// 实测浏览器这条能返回图集。
    /// </summary>
    public async Task<FeedResult> GetFeedScrollAsync(
        int count = 10, int refreshIndex = 2, string endpoint = "tab/feed",
        CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);
        string bv = _profile.BrowserVersion;

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("filterGids", ""),
            new("tag_id", ""),
            new("share_aweme_id", ""),
            new("live_insert_type", ""),
            new("count", count.ToString()),
            new("refresh_index", refreshIndex.ToString()),
            new("video_type_select", "1"),
            new("aweme_pc_rec_raw_data",
                "{\"is_client\":false,\"ff_danmaku_status\":1,\"danmaku_switch_status\":1," +
                "\"is_dash_user\":1,\"is_auto_play\":1,\"is_full_screen\":0,\"is_full_webscreen\":0," +
                "\"is_mute\":1,\"is_speed\":1,\"is_visible\":1,\"related_recommend\":1,\"is_xigua_user\":0}"),
            new("globalwid", ""),
            new("pull_type", "2"),
            new("min_window", "0"),
            new("free_right", "0"),
            new("view_count", "2"),
            new("plug_block", "0"),
            new("ug_source", ""),
            new("creative_id", ""),
            new("pc_client_type", "1"),
            new("pc_libra_divert", "Windows"),
            new("support_h265", "0"),
            new("support_dash", "1"),
            new("webcast_sdk_version", "170400"),
            new("webcast_version_code", "170400"),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "50"),
            new("webid", _profile.EffectiveWebId),
            new("msToken", session.MsToken),
        };

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");

        // 浏览器的 verifyFp/fp 在 a_bogus 之后
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = $"https://www.douyin.com/aweme/v1/web/{endpoint}/?{query}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return FeedResult.Fail($"HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);

            var items = ParseAwemeList(body);
            if (items.Count == 0) items = ParseFeed(body);

            // 关注流诊断：看服务端到底给了什么（是否把我们当游客）
            Log?.Invoke($"[feed:{endpoint}] {items.Count} 条，长度 {body.Length}，前 120 字：{body[..Math.Min(120, body.Length)]}");

            if (items.Count == 0)
            {
                // 结构对不上时把顶层字段打出来，方便定位
                string shape;
                try
                {
                    using var probe = JsonDocument.Parse(body);
                    shape = "顶层字段：" + string.Join(",", probe.RootElement.EnumerateObject().Select(x => x.Name));
                }
                catch (JsonException) { shape = body.Length > 300 ? body[..300] : body; }

                Log?.Invoke("tab/feed 结构：" + shape);
                return FeedResult.Fail("scroll 流没有内容（" + shape + "）", sw.ElapsedMilliseconds);
            }

            Log?.Invoke($"scroll 流 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new FeedResult(items, true, "", sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return FeedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    // ================= 相关推荐 =================

    /// <summary>
    /// 相关推荐：以一条作品为种子，拿"和它相似"的一批。
    ///
    /// 存在的意义是**换池子**：module/feed 反复拉同一批（服务端推荐位有限），
    /// 而 related 以当前视频为种子，每次换种子就是新的一批，
    /// 而且天然贴当前兴趣——用户看得下去的视频，它的相关推荐大概率也看得下去。
    /// </summary>
    public async Task<FeedResult> GetRelatedAsync(
        string awemeId, int count = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(awemeId)) return FeedResult.Fail("没有种子作品 id");

        var session = await EnsureSessionAsync(ct: ct);
        string bv = _profile.BrowserVersion;

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
            new("filterGids", ""),
            new("count", count.ToString()),
            new("refresh_index", "1"),
            new("refer_id", ""),
            new("refer_type", "10"),
            new("awemePcRecRawData", "{\"is_client\":false}"),
            new("Seo-Flag", "0"),
            new("pc_client_type", "1"),
            new("update_version_code", "170400"),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("webid", _profile.EffectiveWebId),
            new("msToken", session.MsToken),
        };

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = "https://www.douyin.com/aweme/v1/web/aweme/related/?" + query;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return FeedResult.Fail($"HTTP {(int)resp.StatusCode}，{body.Length} 字节", sw.ElapsedMilliseconds);

            // 这条接口的 aweme_list 里可能是 {aweme:...} 包装，也可能直接是作品对象；
            // data[].aweme_info 是搜索那套。三种都试一遍。
            var items = ParseAwemeList(body);
            if (items.Count == 0) items = ParseFeed(body);
            if (items.Count == 0) items = ParseSearchStyle(body);

            if (items.Count == 0)
            {
                string shape;
                try
                {
                    using var probe = JsonDocument.Parse(body);
                    shape = string.Join(",", probe.RootElement.EnumerateObject().Select(x => x.Name));
                }
                catch (JsonException) { shape = body.Length > 200 ? body[..200] : body; }

                return FeedResult.Fail($"相关推荐没有内容（{body.Length} 字节，顶层 {shape}）",
                    sw.ElapsedMilliseconds);
            }

            Log?.Invoke($"相关推荐 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new FeedResult(items, true, "", sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return FeedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    // ================= 评论 =================

    /// <summary>
    /// 视频弹幕。路径是抓包确认的（网页播放器真实请求）：
    ///   /aweme/v1/web/danmaku/get_v2/   取弹幕
    ///   /aweme/v1/web/danmaku/conf/get/ 取开关配置
    ///
    /// **按 32 秒分段返回**：请求一次只给一段，响应里的 start_time/end_time 就是这段的范围。
    /// 不是每个视频都有弹幕（实测三个里有一个 danmaku_list 是 null）。
    /// </summary>
    public async Task<DanmakuPage> GetDanmakuAsync(
        string awemeId, long startMs, long endMs, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
            new("item_id", awemeId),
            // 单位是毫秒：传秒的话服务端不认，永远返回第一个 32 秒窗口
            new("start_time", startMs.ToString()),
            new("end_time", endMs.ToString()),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"https://www.douyin.com/aweme/v1/web/danmaku/get_v2/?{query}" +
                     $"&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.douyin.com/video/{awemeId}");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"弹幕 HTTP {(int)resp.StatusCode}");
                return DanmakuPage.Empty;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            long gotStart = root.TryGetProperty("start_time", out var st) ? st.GetInt64() : 0;
            long gotEnd = root.TryGetProperty("end_time", out var et) ? et.GetInt64() : 0;

            var list = new List<DanmakuItem>();
            if (root.TryGetProperty("danmaku_list", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var item = el.Deserialize<DanmakuItem>();
                    if (item is not null && item.Text.Length > 0) list.Add(item);
                }
            }

            Log?.Invoke($"弹幕 {gotStart / 1000}-{gotEnd / 1000}s：{list.Count} 条");
            return new DanmakuPage(list, gotStart, gotEnd);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            Log?.Invoke("弹幕接口失败：" + ex.Message);
            return DanmakuPage.Empty;
        }
    }

    /// <summary>从 "a=1; b=2" 这种 Cookie 串里取某个键的值。</summary>
    private static string CookieValue(string cookies, string key)
    {
        foreach (string part in cookies.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string kv = part.Trim();
            if (kv.StartsWith(key + "=", StringComparison.Ordinal))
                return kv[(key.Length + 1)..];
        }
        return "";
    }


    /// <summary>
    /// 接口 URL 模板：强校验接口直接照抄浏览器发过的 URL，只替换少量参数再重签。
    /// 由 App 层注入（Core 不依赖 WebView2）。
    /// </summary>
    public Func<string, string?>? GetTemplate { get; set; }

    /// <summary>模板缺失时去抓一次（参数是作品 id），返回是否抓到。</summary>
    public Func<string, Task<bool>>? CaptureTemplate { get; set; }

    /// <summary>作废某个路径的模板（设备标识变了时调用，下次会自动重抓）。</summary>
    public Action<string>? ClearTemplate { get; set; }

    /// <summary>
    /// 额外请求头（secsdk 的 `x-tt-session-dtrait` 之类），由 App 层注入。
    ///
    /// 这个头是 secsdk 在浏览器里运行时生成的，Cookie 里推不出来。
    /// 写接口（点赞）缺了它服务端会**静默丢弃**——返回 status_code=0 但状态不变。
    /// </summary>
    public Func<IReadOnlyDictionary<string, string>?>? GetExtraHeaders { get; set; }

    /// <summary>上次尝试抓模板的时间（失败后冷却 5 分钟，避免每次都卡界面）。</summary>
    private DateTime _lastCaptureAttempt = DateTime.MinValue;

    /// <summary>把模板 URL 里的某个参数换成新值（保留其余原样）。</summary>
    private static string SetParam(string query, string name, string value)
    {
        string marker = name + "=";
        string encoded = UrlCodec.Quote(value);

        int i = query.StartsWith(marker, StringComparison.Ordinal)
            ? 0
            : query.IndexOf("&" + marker, StringComparison.Ordinal);

        if (i < 0) return query.Length == 0 ? marker + encoded : query + "&" + marker + encoded;

        int start = i == 0 ? 0 : i + 1;
        int valueStart = start + marker.Length;
        int end = query.IndexOf('&', valueStart);
        if (end < 0) end = query.Length;

        return query[..valueStart] + encoded + query[end..];
    }

    /// <summary>用模板拼出请求 URL：替换 aweme_id / cursor / count / msToken，然后重签。</summary>
    /// <summary>
    /// 模板里的设备标识是否与当前一致。
    ///
    /// 只查 **webid** 和 **verifyFp**（s_v_web_id）——它们只在登录/清浏览器环境时才变。
    /// **不能查 uifid**：服务端每次下发新的，用它判断会导致模板被频繁作废、每次重抓 8 秒。
    /// </summary>
    private bool TemplateMatchesDevice(string template, DouyinSession session)
    {
        string tplWebId = QueryParam(template, "webid");
        string nowWebId = _profile.EffectiveWebId;
        if (tplWebId.Length > 0 && nowWebId.Length > 0 && tplWebId != nowWebId) return false;

        string tplSv = QueryParam(template, "verifyFp");
        string nowSv = session.EffectiveSvWebId;
        if (tplSv.Length > 0 && nowSv.Length > 0 && tplSv != nowSv) return false;

        return true;
    }

    /// <summary>从完整 URL 里取某个 query 参数的值（取不到返回空串）。</summary>
    private static string QueryParam(string url, string name)
    {
        int q = url.IndexOf('?');
        if (q < 0) return "";

        foreach (string part in url[(q + 1)..].Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (part.AsSpan(0, eq).SequenceEqual(name)) return part[(eq + 1)..];
        }
        return "";
    }

    private string? BuildFromTemplate(string template, string awemeId, long cursor, int count,
        DouyinSession session, string? overrideParam = null, string? overrideValue = null)
    {
        int q = template.IndexOf('?');
        if (q < 0) return null;

        string head = template[..(q + 1)];
        string query = template[(q + 1)..];

        int cut = query.IndexOf("&a_bogus=", StringComparison.Ordinal);
        if (cut >= 0) query = query[..cut];
        else if (query.StartsWith("a_bogus=", StringComparison.Ordinal)) query = "";

        if (!string.IsNullOrEmpty(awemeId)) query = SetParam(query, "aweme_id", awemeId);
        if (!string.IsNullOrEmpty(overrideParam) && overrideValue is not null)
            query = SetParam(query, overrideParam, overrideValue);
        else
        {
            query = SetParam(query, "cursor", cursor.ToString());
            query = SetParam(query, "count", count.ToString());
        }

        if (session.MsToken.Length > 0) query = SetParam(query, "msToken", session.MsToken);

        // 模板是**抓取那一刻**的设备环境，里面存着当时的 webid / uifid / s_v_web_id。
        // 设备标识变了（重新登录、清过浏览器数据、换机器）还照抄旧值，就是
        // "新 Cookie 配旧设备"——服务端直接返回空 body，而且**不报错**。
        // 2026-10-25 就因为这个：重新登录后评论全空，主页却正常。
        string webId = _profile.EffectiveWebId;
        if (webId.Length > 0) query = SetParam(query, "webid", webId);

        string uifid = session.EffectiveUifid;
        if (uifid.Length > 0) query = SetParam(query, "uifid", uifid);

        string svWebId = session.EffectiveSvWebId;
        if (svWebId.Length > 0)
        {
            query = SetParam(query, "verifyFp", svWebId);
            query = SetParam(query, "fp", svWebId);
        }

        string sign = _signer.SignQuery(query, "", "www.douyin.com");
        return head + query + "&a_bogus=" + UrlCodec.Quote(sign);
    }

    /// <summary>
    /// 点赞 / 取消点赞。type=1 点赞，0 取消。必须登录。
    /// 路径 /aweme/v1/web/commit/item/digg/ 是网页版真实请求。
    /// </summary>
    public async Task<bool> DiggAsync(string awemeId, bool like, CancellationToken ct = default)
        => await DiggRawAsync(awemeId, like, ct) == 0;

    /// <summary>
    /// 关注 / 取关一个作者。返回 status_code：0 = 成功，8 = 登录失效，其它 = 失败。
    ///
    /// 2026-12-20 按真实浏览器抓包（`--capture-follow`）逐项对齐：
    ///   路径  POST /aweme/v1/web/commit/follow/user/
    ///   body  `type=1&user_id=%s`（1 关注 / 0 取关；`user_id` 是作者的**数字 uid**，
    ///         不是 sec_uid；之前错用了 sec_user_id + action，被 Argus 回 403）
    ///   query 不带任何业务参数；末尾多一个 `uid=md5(自己的数字uid)`（32 位小写 hex）
    ///   Referer  `https://www.douyin.com/?recommend=1`（本页推荐流，不是作者主页）
    ///   头   x-secsdk-csrf-token / x-tt-session-dtrait（从 secsdk-headers.json 注入）/
    ///         uifid；浏览器还带 bd-ticket-guard-*，纯 HTTP 没法生成
    ///
    /// ⚠️ 2026-12-20 事故：老格式（sec_user_id + action）请求被 403 后**整个登录态被作废**。
    /// 新格式第一次实测务必用**不存在的 user_id**，确认不再 403 再真用。
    /// </summary>
    public async Task<int> FollowAsync(string userId, bool follow, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(userId)) return -1;

        var session = await EnsureSessionAsync(ct: ct);
        string selfUid = await GetSelfUidAsync(ct);

        string bv = _profile.BrowserVersion;
        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("pc_client_type", "1"),
            new("pc_libra_divert", "Windows"),
            new("update_version_code", "170400"),
            new("support_h265", "0"),
            new("support_dash", "1"),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "0"),
            new("webid", _profile.EffectiveWebId),
        };

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        // 浏览器请求里的 uid 参数 = md5(自己的数字 uid)，32 位小写 hex。
        // 放进签名输入里（签完再拼 a_bogus / verifyFp / fp）
        if (selfUid.Length > 0)
        {
            string hash = Convert.ToHexString(
                System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(selfUid))).ToLowerInvariant();
            ps.Add(new("uid", hash));
        }

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = $"https://www.douyin.com/aweme/v1/web/commit/follow/user/?{query}";

        string form = $"type={(follow ? "1" : "0")}&user_id={Uri.EscapeDataString(userId)}";

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(form, Encoding.UTF8,
                "application/x-www-form-urlencoded"),
        };
        AddBrowserHeaders(req, session);
        AddSecsdkHeaders(req);

        // 浏览器发的 uifid 是独立请求头，不只是 query 参数
        if (!string.IsNullOrEmpty(uifid))
            req.Headers.TryAddWithoutValidation("uifid", uifid);

        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/?recommend=1");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.douyin.com");

        if (!req.Headers.Contains("x-secsdk-csrf-token"))
        {
            string csrf = CookieValue(session.LoginCookies, "passport_csrf_token");
            if (csrf.Length > 0)
                req.Headers.TryAddWithoutValidation("x-secsdk-csrf-token", csrf);
        }

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"关注 HTTP {(int)resp.StatusCode}，{body.Length} 字节：" +
                            (body.Length > 0 ? body[..Math.Min(160, body.Length)] : "(空 body)"));
                return -1;
            }

            int code = TryReadStatusCode(body, out int sc) ? sc : -1;
            Log?.Invoke(code == 0
                ? $"{(follow ? "关注" : "取关")}成功"
                : $"{(follow ? "关注" : "取关")} status_code={code}：{body[..Math.Min(200, body.Length)]}");

            if (code == 8) ReportLoginExpired();
            return code;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log?.Invoke("关注失败：" + ex.Message);
            return -1;
        }
    }

    /// <summary>
    /// 播放上报：把"这条看了多久"回传给抖音。
    ///
    /// 推荐系统靠观看时长算兴趣权重——只看不报，服务端只知道你"点开过"，
    /// 不知道你看了 3 秒还是 3 分钟，画像就一直很浅，推荐容易停在热门泛内容上。
    ///
    /// 接口：`POST /aweme/v1/web/aweme/stats/`，参数 `aweme_id` + `play_delta`（毫秒）。
    /// ⚠️ **必须 POST**：GET 会回 `404 Unsupported path(Janus)`，
    /// 和 `aweme/listcollection/` 一样的坑（看着像没这个路由，其实是方法不对）。
    /// 实测 `status_code=0`。
    ///
    /// 失败不影响播放，调用方直接 fire-and-forget。
    /// </summary>
    public async Task<bool> ReportPlayAsync(
        string awemeId, long playMs, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(awemeId) || playMs <= 0) return false;

        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
            new("play_delta", playMs.ToString()),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = WebSign.SignUrl(
            "https://www.douyin.com/aweme/v1/web/aweme/stats/", query, uifid);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            // 参数同时放 body：浏览器这两条接口都是表单提交
            Content = new StringContent(
                $"aweme_id={awemeId}&play_delta={playMs}",
                System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        AddBrowserHeaders(req, session);

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return false;

            bool ok = body.Contains("\"status_code\":0", StringComparison.Ordinal);
            if (ok) Log?.Invoke($"[上报] {awemeId} 看了 {playMs / 1000.0:0.#} 秒");
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke("[上报] 失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 登录态失效时触发。
    ///
    /// 抖音对过期的登录态**不返回错误码**，而是静默返回空 body，
    /// 所以只能靠"有 Cookie 但接口拿不到东西"来推断。
    /// 每次会话只报一次，避免刷屏。
    /// </summary>
    public event Action? LoginExpired;

    private bool _loginExpiredReported;

    /// <summary>登录成功后调一下，允许再次报告。</summary>
    public void ResetLoginExpiredFlag() => _loginExpiredReported = false;

    private void ReportLoginExpired()
    {
        if (_loginExpiredReported) return;
        if (Session?.IsLoggedIn != true) return;   // 本来就没登录，不算"失效"

        _loginExpiredReported = true;
        Log?.Invoke("登录态已失效");
        LoginExpired?.Invoke();
    }

    /// <summary>
    /// 校验登录态是否真的还有效。
    ///
    /// 拿一个**不存在的作品 id** 调点赞接口：未登录/失效返回 status_code=8，
    /// 已登录会返回别的错误（作品不存在之类）。不存在的 id 不会产生任何真实点赞，
    /// 所以可以安全地当探针用。
    /// 返回 null 表示网络问题判断不了。
    /// </summary>
    public async Task<bool?> VerifyLoginAsync(CancellationToken ct = default)
    {
        // Session 在第一次请求前是 null。直接返回 false 会让设置页
        // 把"还没加载"显示成"登录已失效，请重新扫码"。
        DouyinSession session;
        try
        {
            session = Session ?? await EnsureSessionAsync(ct: ct);
        }
        catch
        {
            return null;    // 网络问题判断不了
        }

        if (!session.IsLoggedIn) return false;

        // ---- 主探针：profile/self ----
        // 这个接口对"登录态不被服务端认可"会明确回 status_code=8「用户未登录」，
        // 比点赞探针可靠得多：点赞会被风控静默丢弃（status_code 仍是 0），
        // 拿 0 去判断"已登录"就是自欺欺人——2026-10-26 实测，浏览器里
        // 页面已经显示"未登录"，点赞探针却一直说正常。
        try
        {
            var (_, selfBody) = await GetRawAsync(
                "/aweme/v1/web/user/profile/self/", null, useWebSign: true, ct: ct);

            if (TryReadStatusCode(selfBody, out int selfCode))
            {
                if (selfCode == 8)
                {
                    ReportLoginExpired();
                    return false;
                }
                if (selfCode == 0) return true;
            }
        }
        catch
        {
            // profile/self 报错不影响后面的兜底判断
        }

        // ---- 兜底：点赞不存在的作品，看会不会回 8 ----
        int code = await DiggRawAsync("7000000000000000000", true, ct);
        if (code < 0) return null;
        if (code == 8)
        {
            ReportLoginExpired();
            return false;
        }
        return true;
    }

    /// <summary>从响应体里读 status_code；不是 JSON 对象或没有这个字段就返回 false。</summary>
    private static bool TryReadStatusCode(string body, out int code)
    {
        code = -1;
        if (body.Length < 2 || body.TrimStart()[0] != '{') return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("status_code", out var v) && v.ValueKind == JsonValueKind.Number)
            {
                code = v.GetInt32();
                return true;
            }
        }
        catch (JsonException) { }

        return false;
    }

    /// <summary>点赞请求本体，返回 status_code（-1 表示请求失败）。</summary>
    private async Task<int> DiggRawAsync(string awemeId, bool like, CancellationToken ct)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
            new("item_type", "0"),
            new("type", like ? "1" : "0"),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"https://www.douyin.com/aweme/v1/web/commit/item/digg/?{query}" +
                     $"&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        AddSecsdkHeaders(req);
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.douyin.com/video/{awemeId}");

        // 写操作（点赞/关注/评论）必须带 CSRF 头。
        // 优先用**浏览器真实值**（AddSecsdkHeaders 从 secsdk-headers.json 注入的，
        // 实测浏览器发的是 "DOWNGRADE" 而不是 Cookie 里那串 hex）；
        // 没有抓到的值时才回退到 Cookie 里的 passport_csrf_token。
        // 值不对时服务端照样回 status_code=0，但点赞不会真的生效——很难发现。
        if (!req.Headers.Contains("x-secsdk-csrf-token"))
        {
            string csrf = CookieValue(session.LoginCookies, "passport_csrf_token");
            if (csrf.Length > 0)
                req.Headers.TryAddWithoutValidation("x-secsdk-csrf-token", csrf);
        }

        // 试过的、**没用**的补救（2026-10-25 实测，别再重复试）：
        //   · 补 x-tt-token（值取 Cookie 的 x_tt_token）      → 仍然 user_digged=0
        //   · 补 x-tt-session-dtrait                          → 浏览器根本不发这个头
        //   · 把 csrf 换成浏览器真实值 DOWNGRADE               → 仍然 user_digged=0
        // 读接口全部正常、写接口全部静默丢弃，最可能是 TLS 指纹（.NET 的 SChannel
        // 与 Chrome 不同）。要绕过就得换 HTTP 栈，成本高，暂不做。

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"点赞 HTTP {(int)resp.StatusCode}");
                return -1;
            }

            using var doc = JsonDocument.Parse(body);
            int code = doc.RootElement.TryGetProperty("status_code", out var sc) ? sc.GetInt32() : -1;
            Log?.Invoke(code == 0
                ? $"点赞 {(like ? "赞" : "取消")}成功"
                : $"点赞 status_code={code}：{body[..Math.Min(240, body.Length)]}");
            return code;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            Log?.Invoke("点赞失败：" + ex.Message);
            return -1;
        }
    }

    public async Task<CommentPage> GetCommentsAsync(
        string awemeId, long cursor = 0, int count = 20, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        // 参数**完整镜像浏览器**（顺序照抄抓包）。少一个都可能被判无效：
        // 抓包里浏览器发约 40 个参数，我们之前只有 25 个。
        string bv = _profile.BrowserVersion;
        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
            new("pc_img_format", "webp"),
            new("cursor", cursor.ToString()),
            new("count", count.ToString()),
            new("item_type", "0"),
            new("whale_cut_token", ""),
            new("cut_version", "1"),
            new("rcFT", ""),
            new("update_version_code", "170400"),
            new("pc_client_type", "1"),
            new("pc_libra_divert", "Windows"),
            new("support_h265", "0"),
            new("support_dash", "1"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "0"),
            new("webid", _profile.EffectiveWebId),
            new("uifid", session.EffectiveUifid),
            new("verifyFp", session.EffectiveSvWebId),
            new("fp", session.EffectiveSvWebId),
            new("msToken", session.MsToken),
        };

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"https://www.douyin.com/aweme/v1/web/comment/list/?{query}" +
                     $"&a_bogus={UrlCodec.Quote(abogus)}";

        // 优先用「浏览器模板」拼 URL：强校验接口对参数集合/取值极敏感，
        // 自己拼怎么调都差一点（webid 换成浏览器的仍失败），照抄浏览器最稳。
        const string CommentPath = "/aweme/v1/web/comment/list/";
        string? tpl = GetTemplate?.Invoke(CommentPath);

        // 模板是**抓取那一刻**的设备快照（webid / verifyFp 都在里面）。
        // 设备变了还照抄旧值，就是"新 Cookie 配旧设备"——服务端返回空 body 且不报错。
        // 这里直接作废重抓，让设备漂移能**自愈**，而不是等人发现评论没了再去改代码。
        if (tpl is not null && !TemplateMatchesDevice(tpl, session))
        {
            Log?.Invoke("模板的设备标识与当前不一致，作废并重抓");
            ClearTemplate?.Invoke(CommentPath);
            tpl = null;
            _lastCaptureAttempt = DateTime.MinValue;   // 允许立刻重抓，不等冷却
        }

        if (tpl is null && CaptureTemplate is not null
            && DateTime.UtcNow - _lastCaptureAttempt > TimeSpan.FromMinutes(5))
        {
            // 抓模板要起一次浏览器，失败了不能每次都重来（否则界面一直卡）
            _lastCaptureAttempt = DateTime.UtcNow;
            Log?.Invoke("首次使用，正在抓取接口模板（约 5 秒）…");
            if (await CaptureTemplate(awemeId)) tpl = GetTemplate?.Invoke(CommentPath);
        }

        if (tpl is not null)
        {
            string? fromTemplate = BuildFromTemplate(tpl, awemeId, cursor, count, session);
            if (fromTemplate is not null)
            {
                url = fromTemplate;
                Log?.Invoke("评论使用模板 URL");
            }
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);

        // 只发最小头集。实测（--webtest）：同样的 URL + 同样的 Cookie，
        // 用「Cookie/UA/Referer/Accept」四个头 → 200 + 两万多字节评论；
        // 用 AddBrowserHeaders 的全套头 → 空 body。
        // 多发 sec-ch-ua / sec-fetch-* / priority 反而被挡。
        req.Headers.TryAddWithoutValidation("Cookie", session.CookieHeader);
        req.Headers.TryAddWithoutValidation("User-Agent", _profile.UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.douyin.com/video/{awemeId}");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"评论 HTTP {(int)resp.StatusCode}");
                return CommentPage.Empty;
            }

            var page = ParseComments(body, cursor, count);

            // 注意：空响应**不要**立刻清模板。
            // 连切视频、请求过密都会返回空，清掉只会导致下次又花 5 秒重抓。
            // 模板本身参数是稳定的，留着更划算。

            // 空 body 时把状态码和关键响应头打出来——服务端拒绝的原因通常在这里
            bool emptyBody = body.Length == 0;
            if (page.Comments.Count == 0)
            {
                var hs = resp.Headers
                    .Where(h => h.Key.StartsWith("x-tt", StringComparison.OrdinalIgnoreCase)
                             || h.Key.StartsWith("x-ms", StringComparison.OrdinalIgnoreCase)
                             || h.Key.Contains("ratelimit", StringComparison.OrdinalIgnoreCase)
                             || h.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                    .Select(h => $"{h.Key}={string.Join(",", h.Value)}");
                Log?.Invoke($"评论空响应 HTTP {(int)resp.StatusCode}，长度 {body.Length}，头：{string.Join(" | ", hs)}");
            }

            // 只有**空 body**才是登录态失效的信号。
            // 作品本来没有评论时，服务端会返回一个正常的 JSON（comments 为空数组），
            // 那种情况报"登录失效"是误报——零评论的作品很常见。
            if (emptyBody) ReportLoginExpired();

            Log?.Invoke("[评论URL] " + url);

            Log?.Invoke(page.Comments.Count == 0
                ? $"评论 0 条，原始返回：{body[..Math.Min(300, body.Length)]}"
                : $"评论 {page.Comments.Count} 条 / 共 {page.Total}");
            return page;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log?.Invoke("评论请求失败：" + ex.Message);
            return CommentPage.Empty;
        }
    }

    /// <summary>拉某条评论下的回复。</summary>
    public async Task<CommentPage> GetCommentRepliesAsync(
        string awemeId, string commentId, long cursor = 0, int count = 20, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("item_id", awemeId),
            new("comment_id", commentId),
            new("cursor", cursor.ToString()),
            new("count", count.ToString()),
            new("item_type", "0"),
            new("whale_cut_token", ""),
            new("cut_version", "1"),
            new("rcFT", ""),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = $"https://www.douyin.com/aweme/v1/web/comment/list/reply/?{query}" +
                     $"&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.douyin.com/video/{awemeId}");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"回复 HTTP {(int)resp.StatusCode}");
                return CommentPage.Empty;
            }

            var page = ParseComments(body, cursor, count);
            Log?.Invoke($"回复 {page.Comments.Count} 条");
            return page;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log?.Invoke("回复请求失败：" + ex.Message);
            return CommentPage.Empty;
        }
    }

    private static CommentPage ParseComments(string json, long cursor, int count)
    {
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return CommentPage.Empty;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("comments", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return CommentPage.Empty;

        var list = new List<Comment>();
        foreach (var c in arr.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            var item = c.Deserialize<Comment>(JsonOptions);
            if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
        }

        bool hasMore = root.TryGetProperty("has_more", out var hm)
                       && hm.ValueKind == JsonValueKind.Number && hm.GetInt32() != 0;
        long next = root.TryGetProperty("cursor", out var cur) && cur.ValueKind == JsonValueKind.Number
            ? cur.GetInt64()
            : cursor + count;
        long total = root.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number
            ? t.GetInt64()
            : 0;

        return new CommentPage(list, hasMore, next, total);
    }

    // ================= 用户作品 =================

    /// <summary>
    /// 拉某个作者的作品列表。
    ///
    /// 图集作品只能从这里拿到——推荐流（module/feed）实测扫 48 条，
    /// images 字段一条都没有，全是视频。要看图集必须走作者主页。
    /// </summary>
    public async Task<FeedResult> GetUserPostsAsync(
        string secUid, long maxCursor = 0, int count = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(secUid)) return FeedResult.Fail("缺少 sec_uid");

        var session = await EnsureSessionAsync(ct: ct);
        string bv = _profile.BrowserVersion;

        // 参数顺序照 2026-08-16 的抓包（46 项）。
        // 这个接口和推荐流不是一套参数：version_code 是 290100 / 29.1.0，
        // 还多出 publish_video_strategy_type、from_user_page、support_dash 这些。
        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("sec_user_id", secUid),
            new("max_cursor", maxCursor.ToString()),
            new("locate_query", "false"),
            new("show_live_replay_strategy", "1"),
            new("need_time_list", maxCursor == 0 ? "1" : "0"),
            new("time_list_query", "0"),
            new("whale_cut_token", ""),
            new("cut_version", "1"),
            new("count", count.ToString()),
            new("publish_video_strategy_type", "2"),
            new("from_user_page", "1"),   // 0=自己主页，1=他人主页
            new("update_version_code", "170400"),
            new("pc_client_type", "1"),
            new("pc_libra_divert", "Windows"),
            new("support_h265", "1"),
            new("support_dash", "1"),
            new("cpu_core_num", _profile.CpuCores.ToString()),
            new("version_code", "290100"),
            new("version_name", "29.1.0"),
            new("cookie_enabled", "true"),
            new("screen_width", _profile.ScreenWidth.ToString()),
            new("screen_height", _profile.ScreenHeight.ToString()),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Chrome"),
            new("browser_version", bv),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", bv),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("device_memory", _profile.DeviceMemory.ToString()),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "0"),
        };

        string uifid = session.EffectiveUifid;
        // 强校验接口用浏览器真实 webid（本机随机值会被拒，实测空 body）
        ps.Add(new("webid", _profile.EffectiveWebId));
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");

        // a_bogus 是对不含自己的 query 算的，算完再拼进去；
        // verifyFp/fp 在这个接口里位于 a_bogus 之后（推荐流在之前）
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        // 作者主页在 secsdk 的 webSign 策略表里，整条 query 还要再签一次
        //
        // 注意：**不要**给这个接口套"浏览器模板"。
        // 视频页不会发出 aweme/post 请求，模板根本抓不到，
        // 每次抓都要白等 14 秒（实测日志：[模板] 一条都没抓到），
        // 表现就是"打开主页卡很久"。这条接口用自己拼的参数一直能正常工作。
        string url = WebSign.SignUrl(
            "https://www.douyin.com/aweme/v1/web/aweme/post/", query, uifid);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.douyin.com/user/{secUid}");

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"[主页] HTTP {(int)resp.StatusCode}，长度 {body.Length}");
                return FeedResult.Fail($"HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);
            }

            var items = ParseAwemeList(body);

            if (items.Count == 0)
            {
                // 空 body 是登录态失效；**有 body 却解析不出作品**是另一回事
                // （参数/签名被拒、接口结构变了），别混成一句"没有作品"。
                var hs = resp.Headers
                    .Where(h => h.Key.StartsWith("x-tt", StringComparison.OrdinalIgnoreCase)
                             || h.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                    .Select(h => $"{h.Key}={string.Join(",", h.Value)}");
                string shape = body.Length == 0
                    ? "(空 body)"
                    : body[..Math.Min(200, body.Length)].Replace('\n', ' ');

                Log?.Invoke($"[主页] 0 条，HTTP {(int)resp.StatusCode}，长度 {body.Length}，头：{string.Join(" | ", hs)}");
                Log?.Invoke("[主页URL] " + url);

                if (body.Length == 0) ReportLoginExpired();
                return FeedResult.Fail($"没有作品：{shape}", sw.ElapsedMilliseconds);
            }

            Log?.Invoke($"用户作品 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new FeedResult(items, true, "", sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return FeedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 用户主页的 aweme_list 是**对象数组**（不像推荐流是 cards[].aweme 字符串），
    /// 直接反序列化就行。数组里可能有 null 占位，跳过。
    /// </summary>
    private static List<Aweme> ParseAwemeList(string json)
    {
        var list = new List<Aweme>();
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 作者主页 / tab 流：{aweme_list:[...]}
            if (root.TryGetProperty("aweme_list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var item = a.Deserialize<Aweme>(JsonOptions);
                    if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
                }
            }
            // 关注流：{cursor, data:[...], has_more} —— 结构和 aweme_list 完全不同
            else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in data.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;

                    // data 里可能是 {aweme:{...}}，也可能直接是作品对象
                    var node = a.TryGetProperty("aweme", out var inner)
                               && inner.ValueKind == JsonValueKind.Object
                        ? inner
                        : a;

                    var item = node.Deserialize<Aweme>(JsonOptions);
                    if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
                }
            }
            // 作品详情：{aweme_detail:{...}}
            else if (root.TryGetProperty("aweme_detail", out var detail)
                     && detail.ValueKind == JsonValueKind.Object)
            {
                var item = detail.Deserialize<Aweme>(JsonOptions);
                if (item is not null && !string.IsNullOrEmpty(item.Id)) list.Add(item);
            }
        }
        catch (JsonException) { }
        return list;
    }

    /// <summary>
    /// `data[].aweme_info` 那套结构（搜索、相关推荐）。
    /// `aweme_list` 在这些接口里是 null，数据全在 data 里，还混着用户卡片 / 直播 / 话题。
    /// </summary>
    private static List<Aweme> ParseSearchStyle(string json)
    {
        var list = new List<Aweme>();
        if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{') return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            CollectAwemeInfo(doc.RootElement, list);
        }
        catch (JsonException) { }

        return list;
    }

    /// <summary>从已解析的根节点里挑出 data[].aweme_info。单条坏数据不能带走整页。</summary>
    private static void CollectAwemeInfo(JsonElement root, List<Aweme> list)
    {
        if (!root.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

        foreach (var node in arr.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            if (!node.TryGetProperty("aweme_info", out var ai)) continue;
            if (ai.ValueKind != JsonValueKind.Object) continue;

            try
            {
                var a = ai.Deserialize<Aweme>(JsonOptions);
                if (a is not null && !string.IsNullOrEmpty(a.Id)) list.Add(a);
            }
            catch (JsonException) { }
        }
    }

    /// <summary>
    /// 作品详情。需要 webSign 签名，返回单条作品的完整结构。
    ///
    /// 注意：**PC 端接口没有 IP 属地**。曾经以为详情接口会给，实测（把 109KB
    /// 完整响应存盘后 grep）列表和详情里都没有 ip_label，region 恒为空，
    /// 登录态下也一样。评论区倒是有 ip_label。
    /// 成本：每个作品一次请求，所以调用方要自己做防抖和缓存。
    /// </summary>
    public async Task<Aweme?> GetAwemeDetailAsync(string awemeId, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("aweme_id", awemeId),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        // 详情接口在 secsdk 的 webSign 策略表里
        string url = WebSign.SignUrl(
            "https://www.douyin.com/aweme/v1/web/aweme/detail/", query, uifid);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log?.Invoke($"详情 HTTP {(int)resp.StatusCode}");
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("aweme_detail", out var d)
                || d.ValueKind != JsonValueKind.Object)
            {
                Log?.Invoke("详情里没有 aweme_detail");
                return null;
            }

            var item = d.Deserialize<Aweme>(JsonOptions);
            Log?.Invoke(d.TryGetProperty("user_digged", out var ud)
                ? $"详情 ok，user_digged={ud}"
                : "详情 ok，但没有 user_digged 字段");
            return item;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log?.Invoke("详情请求失败：" + ex.Message);
            return null;
        }
    }

    // ================= 播放 =================

    /// <summary>
    /// 播放入口。服务端 302 到 CDN，mpv 自己跟随重定向即可
    /// —— 不在这里解析最终地址，因为 CDN 链接有时效，早解析反而容易过期。
    /// </summary>
    public static string BuildPlayUrl(string videoUri, string ratio = "1080p")
        => $"{PlayEndpoint}?video_id={videoUri}&ratio={ratio}&line=0";

    /// <summary>探针：确认这个 uri 现在真的能拉出 MP4 字节。</summary>
    public async Task<StreamProbe> ProbeStreamAsync(
        string videoUri, string ratio = "1080p", CancellationToken ct = default)
    {
        string url = BuildPlayUrl(videoUri, ratio);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
        req.Headers.TryAddWithoutValidation("Range", "bytes=0-1023");
        req.Headers.TryAddWithoutValidation("User-Agent", _profile.UserAgent);

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            string host = resp.RequestMessage?.RequestUri?.Host ?? "?";
            string type = resp.Content.Headers.ContentType?.MediaType ?? "?";
            return new StreamProbe(
                resp.IsSuccessStatusCode, (int)resp.StatusCode, type,
                sw.ElapsedMilliseconds, host, $"{resp.StatusCode} {type} @{host}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return new StreamProbe(false, 0, "?", sw.ElapsedMilliseconds, "?", ex.Message);
        }
    }

    // ================= 喜欢 / 收藏（2026-10-26 实测打通）=================

    /// <summary>自己的 sec_uid。登录后从 profile/self 取一次就缓存。</summary>
    private string _selfSecUid = "";

    /// <summary>自己的数字 uid（关注接口 body 里要的是作者的 **数字 uid**，不是 sec_uid）。</summary>
    private string _selfUid = "";

    /// <summary>自己的数字 uid（profile/self 的 user.uid）。关注请求的 `uid` 查询参数用。</summary>
    public async Task<string> GetSelfUidAsync(CancellationToken ct = default)
    {
        if (_selfUid.Length > 0) return _selfUid;
        await GetSelfSecUidAsync(ct);
        return _selfUid;
    }

    /// <summary>第一个收藏夹的 id（"我的收藏"默认夹）。</summary>
    private string _collectsId = "";

    /// <summary>
    /// 拿自己的 sec_uid。
    ///
    /// **只有登录有效时才有**：登录态失效时 profile/self 返回 <c>status_code=8</c>，
    /// user 是 null。之前误以为"这个接口另有门槛、sec_uid 只能靠浏览器抠"，
    /// 其实登录一恢复它就正常返回了（2026-10-26 更正）。
    /// </summary>
    public async Task<string> GetSelfSecUidAsync(CancellationToken ct = default)
    {
        if (_selfSecUid.Length > 0) return _selfSecUid;

        try
        {
            var (_, body) = await GetRawAsync(
                "/aweme/v1/web/user/profile/self/", null, useWebSign: true, ct: ct);
            if (body.Length == 0) return "";

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("user", out var user) &&
                user.ValueKind == JsonValueKind.Object &&
                user.TryGetProperty("sec_uid", out var su) && su.ValueKind == JsonValueKind.String)
            {
                _selfSecUid = su.GetString() ?? "";
                if (user.TryGetProperty("uid", out var uidElem))
                {
                    _selfUid = uidElem.ValueKind switch
                    {
                        JsonValueKind.String => uidElem.GetString() ?? "",
                        JsonValueKind.Number => uidElem.GetRawText(),
                        _ => "",
                    };
                }
                if (_selfSecUid.Length > 0)
                {
                    string nick = user.TryGetProperty("nickname", out var nk) ? nk.GetString() ?? "" : "";
                    Log?.Invoke($"已取到自己的 sec_uid（{(nick.Length > 0 ? nick : "?")}）");
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("取 sec_uid 失败：" + ex.Message);
        }

        return _selfSecUid;
    }

    /// <summary>登录后清缓存（重新登录换了账号，sec_uid 也会变）。</summary>
    public void ClearSelfIdentity()
    {
        _selfSecUid = "";
        _selfUid = "";
        _collectsId = "";
    }

    /// <summary>
    /// 喜欢列表。
    /// <paramref name="maxCursor"/> 传上一次响应里的 <c>max_cursor</c>（毫秒时间戳），
    /// 首次传 "0"。传页码会一直拿到第一页——这是实测踩过的坑。
    /// </summary>
    public async Task<PagedResult> GetLikedAsync(
        string secUid, string maxCursor = "0", int count = 20, CancellationToken ct = default)
    {
        if (secUid.Length == 0) return PagedResult.Fail("没有 sec_uid（未登录）");

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("sec_user_id", secUid),
            new("max_cursor", maxCursor),
            new("count", count.ToString()),
            new("publish_video_strategy_type", "2"),
        };

        return await GetPagedAsync("/aweme/v1/web/aweme/favorite/", ps, "max_cursor", ct);
    }

    /// <summary>拿第一个收藏夹 id（"我的收藏"）。</summary>
    public async Task<string> GetDefaultCollectsIdAsync(CancellationToken ct = default)
    {
        if (_collectsId.Length > 0) return _collectsId;

        try
        {
            var (_, body) = await GetRawAsync("/aweme/v1/web/collects/list/", new[]
            {
                new KeyValuePair<string, string>("count", "20"),
                new KeyValuePair<string, string>("cursor", "0"),
            }, useWebSign: true, ct: ct);

            if (body.Length == 0) return "";

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("collects_list", out var list) &&
                list.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in list.EnumerateArray())
                {
                    // 优先 collects_id_str（字符串形式），退回数字形式
                    if (g.TryGetProperty("collects_id_str", out var s) && s.ValueKind == JsonValueKind.String)
                    {
                        _collectsId = s.GetString() ?? "";
                    }
                    else if (g.TryGetProperty("collects_id", out var n))
                    {
                        _collectsId = n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : n.ToString();
                    }

                    if (_collectsId.Length > 0)
                    {
                        string name = g.TryGetProperty("collects_name", out var nm) ? nm.GetString() ?? "" : "";
                        string total = g.TryGetProperty("total_number", out var tn) ? tn.ToString() : "?";
                        Log?.Invoke($"收藏夹「{name}」{total} 条");
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("取收藏夹失败：" + ex.Message);
        }

        return _collectsId;
    }

    /// <summary>
    /// 收藏夹里的作品。
    /// 参数名是 <c>collects_id</c>（带 s）——传 <c>collect_id</c> 会返回
    /// <c>aweme_list:null</c>，不报错就是空，很难查。
    /// </summary>
    public async Task<PagedResult> GetCollectedAsync(
        string collectsId, string cursor = "0", int count = 20, CancellationToken ct = default)
    {
        if (collectsId.Length == 0) return PagedResult.Fail("没有收藏夹（未登录或没有收藏）");

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("collects_id", collectsId),
            new("cursor", cursor),
            new("count", count.ToString()),
        };

        return await GetPagedAsync("/aweme/v1/web/collects/video/list/", ps, "cursor", ct);
    }

    /// <summary>
    /// 默认收藏夹（全部收藏，就是手机端那个"默认收藏夹"）。
    ///
    /// ⚠️ **必须用 POST**。这条接口用 GET 会回 `404 Unsupported path(Janus)`，
    /// 看起来像"网关没这个路由"，其实只是方法不对——
    /// 2026-10-26 就是被这个骗了，写成"接口不存在"；12-08 抓包才看到浏览器发的是
    /// **POST 表单**（`Content-Type: application/x-www-form-urlencoded`）。
    ///
    /// 参数走 body：`count=20&cursor=0`；cursor 从响应里取（毫秒时间戳）。
    /// 和 `collects/video/list` 的区别：那条要 `collects_id`（某个自建夹子），
    /// 这条不传 id，给的是**全部收藏**。
    /// </summary>
    public async Task<PagedResult> GetAllCollectedAsync(
        string cursor = "0", int count = 20, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("publish_video_strategy_type", "2"),
        };
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = WebSign.SignUrl(
            "https://www.douyin.com/aweme/v1/web/aweme/listcollection/", query, uifid);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent($"count={count}&cursor={cursor}",
                System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        AddBrowserHeaders(req, session);

        // 收藏页的 Referer 是 user/self?showTab=favorite_collection，
        // 换成别的会被当成异常请求
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer",
            "https://www.douyin.com/user/self?showTab=favorite_collection");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.douyin.com");
        req.Headers.TryAddWithoutValidation("x-secsdk-csrf-token", "DOWNGRADE");

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return PagedResult.Fail($"HTTP {(int)resp.StatusCode}，{body.Length} 字节", sw.ElapsedMilliseconds);

            var items = ParseFeed(body);
            string next = "";
            bool hasMore = false;

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.Number)
                    next = c.GetInt64().ToString();
                if (doc.RootElement.TryGetProperty("has_more", out var hm))
                    hasMore = hm.ValueKind switch
                    {
                        JsonValueKind.Number => hm.GetInt64() != 0,
                        JsonValueKind.True => true,
                        _ => false,
                    };
            }
            catch (JsonException) { }

            if (items.Count == 0)
                return PagedResult.Fail($"没有内容（{body.Length} 字节）", sw.ElapsedMilliseconds);

            Log?.Invoke($"默认收藏夹 {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new PagedResult(items, true, "", sw.ElapsedMilliseconds, next, hasMore);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            Log?.Invoke("默认收藏夹失败：" + ex.Message);
            return PagedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>喜欢/收藏共用的请求+解析（都要 webSign）。</summary>
    private async Task<PagedResult> GetPagedAsync(
        string path, List<KeyValuePair<string, string>> ps,
        string cursorField, CancellationToken ct)
    {
        var session = await EnsureSessionAsync(ct: ct);

        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = WebSign.SignUrl("https://www.douyin.com" + path, query, session.EffectiveUifid);

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddBrowserHeaders(req, session);
            AddSecsdkHeaders(req);

            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            PickUpTokens(resp, session);

            if (!resp.IsSuccessStatusCode)
                return PagedResult.Fail($"HTTP {(int)resp.StatusCode}，{body.Length} 字节", sw.ElapsedMilliseconds);

            var items = ParseFeed(body);
            string next = "";
            bool hasMore = false;

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty(cursorField, out var c) && c.ValueKind == JsonValueKind.Number)
                    next = c.GetInt64().ToString();
                if (doc.RootElement.TryGetProperty("has_more", out var hm))
                    hasMore = hm.ValueKind switch
                    {
                        JsonValueKind.Number => hm.GetInt64() != 0,
                        JsonValueKind.True => true,
                        _ => false,
                    };
            }
            catch (JsonException) { }

            if (items.Count == 0)
                return PagedResult.Fail($"没有内容（{body.Length} 字节）", sw.ElapsedMilliseconds);

            Log?.Invoke($"{path} {items.Count} 条 / {sw.ElapsedMilliseconds}ms");
            return new PagedResult(items, true, "", sw.ElapsedMilliseconds, next, hasMore);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 除了主动取消，什么异常都转成"加载失败"返回。
            // 以前只接 HttpRequestException，空引用之类的会直接冒到界面上，
            // 用户只看到一句 "Object reference not set..."，日志里也没有堆栈。
            sw.Stop();
            Log?.Invoke($"{path} 失败：{ex.GetType().Name} {ex.Message}");
            return PagedResult.Fail(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    // ================= 诊断 =================

    /// <summary>
    /// 诊断用：按标准签名流程请求任意 `/aweme/v1/web/` 路径，原样返回状态码和 body。
    ///
    /// 只给探针用——排查"某个接口到底返回什么"时，比一个个加专用方法快得多。
    /// 不做解析，也不吞异常（网络错误直接抛，让调用方看见）。
    /// </summary>
    /// <summary>
    /// 探针专用：完全自定义 method / 签名开关 / csrf / Referer / 额外头，返回状态码、body 和响应头。
    /// 排查某个写接口为什么 403 时用得上（403 的提示往往只在响应头里）。
    /// </summary>
    public async Task<(int Status, string Body, Dictionary<string, string> Headers)> GetRawExAsync(
        string path, IEnumerable<KeyValuePair<string, string>>? extra = null,
        string method = "GET", bool useWebSign = false, bool csrf = false,
        string? referer = null, string formBody = "",
        Dictionary<string, string>? addHeaders = null, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
        };
        if (extra is not null) ps.AddRange(extra);
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = useWebSign
            ? WebSign.SignUrl("https://www.douyin.com" + path, query, uifid)
            : "https://www.douyin.com" + path + "?" + query;

        using var req = new HttpRequestMessage(
            method.Equals("POST", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get, url);

        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            req.Content = new StringContent(formBody ?? "",
                System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
        }

        AddBrowserHeaders(req, session);
        AddSecsdkHeaders(req);

        if (!string.IsNullOrEmpty(referer))
        {
            req.Headers.Remove("Referer");
            req.Headers.TryAddWithoutValidation("Referer", referer);
        }

        if (csrf)
        {
            if (!req.Headers.Contains("x-secsdk-csrf-token"))
                req.Headers.TryAddWithoutValidation("x-secsdk-csrf-token", "DOWNGRADE");
        }

        if (addHeaders is not null)
            foreach (var (k, v) in addHeaders)
                req.Headers.TryAddWithoutValidation(k, v);

        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);

        var hs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in resp.Headers) hs[h.Key] = string.Join(",", h.Value);
        foreach (var h in resp.Content.Headers) hs[h.Key] = string.Join(",", h.Value);

        return ((int)resp.StatusCode, body, hs);
    }

    public async Task<(int Status, string Body)> GetRawAsync(
        string path, IEnumerable<KeyValuePair<string, string>>? extra = null,
        bool useWebSign = false, string? referer = null, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
        };
        if (extra is not null) ps.AddRange(extra);
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        // 搜索这类接口在 secsdk 的 webSign 策略表里，不签就回「请先登录」(2483)
        string url = useWebSign
            ? WebSign.SignUrl("https://www.douyin.com" + path, query, session.EffectiveUifid)
            : "https://www.douyin.com" + path + "?" + query;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        AddSecsdkHeaders(req);      // 有些接口（如 profile/self）认这个

        // 搜索这类接口会校验 Referer 是不是搜索页
        if (!string.IsNullOrEmpty(referer))
        {
            req.Headers.Remove("Referer");
            req.Headers.TryAddWithoutValidation("Referer", referer);
        }

        // 搜索还要 x-tt-token（值就是 Cookie 里的 x_tt_token）
        string ttToken = CookieValue(session.LoginCookies, "x_tt_token");
        if (ttToken.Length > 0)
            req.Headers.TryAddWithoutValidation("x-tt-token", ttToken);

        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// 诊断用：POST 表单到任意 `/aweme/v1/web/` 路径。
    ///
    /// 有些接口**只认 POST**：`aweme/listcollection/` 用 GET 会回
    /// `404 Unsupported path(Janus)`，看着像"没这个路由"，其实是方法不对。
    /// 这个坑踩过一次（2026-10-26 结论写成"接口不存在"，12-08 抓包才发现是 POST）。
    /// </summary>
    public async Task<(int Status, string Body)> PostRawAsync(
        string path, string formBody,
        IEnumerable<KeyValuePair<string, string>>? extra = null,
        bool useWebSign = true, string? referer = null, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
        };
        if (extra is not null) ps.AddRange(extra);
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = useWebSign
            ? WebSign.SignUrl("https://www.douyin.com" + path, query, session.EffectiveUifid)
            : "https://www.douyin.com" + path + "?" + query;

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(formBody ?? "",
                System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        AddBrowserHeaders(req, session);
        AddSecsdkHeaders(req);

        // 收藏页的 Referer 是 user/self?showTab=favorite_collection
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer",
            referer ?? "https://www.douyin.com/user/self?showTab=favorite_collection");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.douyin.com");
        req.Headers.TryAddWithoutValidation("x-secsdk-csrf-token", "DOWNGRADE");

        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// 诊断用：返回推荐流的**原始 body**（不解析）。
    /// 想确认某个字段（比如话题标签 text_extra）到底有没有、长什么样，只能看原文。
    /// </summary>
    public async Task<string> GetFeedRawAsync(int count = 6, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        int refreshIndex = _refreshIndex++;
        var ps = _profile.FeedParams(count, "", session.MsToken, refreshIndex, session.EffectiveUifid);

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        string url = "https://www.douyin.com/aweme/v1/web/module/feed/?" + query +
                     $"&a_bogus={UrlCodec.Quote(abogus)}" +
                     $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);

        using var resp = await _http.SendAsync(req, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// 搜索作品。**必须用 x_bogus 签名**——用 a_bogus 会返回 2483「请先登录」。
    ///
    /// 参数表来自实测（2026-10）：`sort_type` 0=综合 1=最多赞 2=最新，
    /// `publish_time` 0=不限 1=一天 7=一周 182=半年。
    /// 第二页起要带上一页返回的 `search_id`。
    /// </summary>
    public async Task<(int Status, string Body)> SearchRawAsync(
        string keyword, int offset = 0, string? searchId = null,
        int sortType = 0, int publishTime = 0, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("search_channel", "aweme_video_web"),
            new("sort_type", sortType.ToString()),
            new("publish_time", publishTime.ToString()),
            new("keyword", keyword),
            new("search_source", "switch_tab"),
            new("query_correct_type", "1"),
            new("is_filter_search", sortType > 0 || publishTime > 0 ? "1" : "0"),
            new("from_group_id", ""),
            new("offset", offset.ToString()),
        };

        if (offset > 0 && !string.IsNullOrEmpty(searchId))
            ps.Add(new("search_id", searchId));

        ps.Add(new("count", "10"));
        ps.AddRange(_profile.PlatformParams());
        ps.Add(new("webid", _profile.EffectiveWebId));

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);

        // x_bogus：query + UA + 时间戳。UA 必须和请求头发出去的完全一致
        uint ts = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string xb = XBogus.Sign(query, "", _profile.UserAgent, ts);

        // x_bogus 里含 / 和 +，**不能 URL 编码**（编码后值就变了，服务端校验不过）
        string url = "https://www.douyin.com/aweme/v1/web/search/item/?" + query +
                     $"&X-Bogus={xb}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddBrowserHeaders(req, session);
        req.Headers.Remove("Referer");
        req.Headers.TryAddWithoutValidation("Referer",
            $"https://www.douyin.com/search/{Uri.EscapeDataString(keyword)}" +
            $"?publish_time={publishTime}&sort_type={sortType}&source=tab_search&type=video");

        // 抓包发现浏览器把 uifid 当**请求头**发（不只是 query 参数），补上
        if (!string.IsNullOrEmpty(uifid))
            req.Headers.TryAddWithoutValidation("uifid", uifid);

        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// 精确复刻浏览器搜索请求（参数和头都照 Edge F12 复制出来的 cURL）。
    ///
    /// 和 <see cref="SearchRawAsync"/> 的区别：
    ///   · 用 **a_bogus**（不是 x_bogus，之前被知乎文章误导了）
    ///   · webid 用浏览器真实值（和我们 webid.txt 里的不一致）
    ///   · 补齐 enable_history / disable_rs / need_filter_settings /
    ///     list_type / pc_search_top_1_params 这 5 个参数
    ///   · 头带上 sec-ch-ua 系列和 uifid
    /// </summary>
    public async Task<(int Status, string Body)> SearchRawAsync2(
        string keyword, int offset = 0, CancellationToken ct = default)
    {
        var session = await EnsureSessionAsync(ct: ct);

        // 与浏览器完全一致（cURL 里就是这个 UA 和 webid）
        const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                          "(KHTML, like Gecko) Chrome/155.0.0.0 Safari/537.36 Edg/155.0.0.0";
        // 先试自己的 webid（与 session.json 的 Cookie 配套）；
        // 想试浏览器的值就改成 "7548817309171861034"
        string webId = _profile.EffectiveWebId;

        var ps = new List<KeyValuePair<string, string>>
        {
            new("device_platform", "webapp"),
            new("aid", "6383"),
            new("channel", "channel_pc_web"),
            new("search_channel", "aweme_video_web"),
            new("enable_history", "1"),
            new("keyword", keyword),
            new("search_source", "normal_search"),
            new("query_correct_type", "1"),
            new("is_filter_search", "0"),
            new("from_group_id", ""),
            new("disable_rs", "0"),
            new("offset", offset.ToString()),
            new("count", "16"),
            new("need_filter_settings", "1"),
            new("list_type", "single"),
            new("pc_search_top_1_params", "{\"enable_ai_search_top_1\":1}"),
            new("update_version_code", "170400"),
            new("pc_client_type", "1"),
            new("pc_libra_divert", "Windows"),
            new("support_h265", "1"),
            new("support_dash", "1"),
            new("cpu_core_num", "16"),
            new("version_code", "170400"),
            new("version_name", "17.4.0"),
            new("cookie_enabled", "true"),
            new("screen_width", "2048"),
            new("screen_height", "1152"),
            new("browser_language", "zh-CN"),
            new("browser_platform", "Win32"),
            new("browser_name", "Edge"),
            new("browser_version", "155.0.0.0"),
            new("browser_online", "true"),
            new("engine_name", "Blink"),
            new("engine_version", "155.0.0.0"),
            new("os_name", "Windows"),
            new("os_version", "10"),
            new("device_memory", "16"),
            new("platform", "PC"),
            new("downlink", "10"),
            new("effective_type", "4g"),
            new("round_trip_time", "100"),
            new("webid", webId),
        };

        string uifid = session.EffectiveUifid;
        if (!string.IsNullOrEmpty(uifid)) ps.Add(new("uifid", uifid));
        ps.Add(new("msToken", session.MsToken));

        string query = UrlCodec.ToQuery(ps);
        string abogus = _signer.SignQuery(query, "", "www.douyin.com");
        query += $"&a_bogus={UrlCodec.Quote(abogus)}" +
                 $"&verifyFp={session.EffectiveSvWebId}&fp={session.EffectiveSvWebId}";

        string url = "https://www.douyin.com/aweme/v1/web/search/item/?" + query;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", session.CookieHeader);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("Referer",
            $"https://www.douyin.com/search/{Uri.EscapeDataString(keyword)}?type=video");
        req.Headers.TryAddWithoutValidation("priority", "u=1, i");
        req.Headers.TryAddWithoutValidation("sec-ch-ua",
            "\"Microsoft Edge\";v=\"155\", \"Chromium\";v=\"155\", \"Not(A:Brand\";v=\"24\"");
        req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
        req.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
        req.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
        req.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
        if (!string.IsNullOrEmpty(uifid))
            req.Headers.TryAddWithoutValidation("uifid", uifid);

        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// 搜索视频，返回解析好的一页。
    ///
    /// **2026-10-27 打通**：之前一直返回 2483，根因是用错了签名——
    /// 浏览器现在只发 `a_bogus`，`X-Bogus` 早就废弃了。
    /// 照真实请求用 a_bogus + 完整参数后实测 `status_code=0`、一页 16 条。
    ///
    /// 响应结构和推荐流完全不同：数据在 `data[].aweme_info`，
    /// 而 `aweme_list` 是 **null**。`data` 里还混着用户卡片、直播、话题，
    /// 只取带 `aweme_info` 的节点。
    /// </summary>
    public async Task<SearchPage> SearchAsync(
        string keyword, int offset = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return SearchPage.Fail("关键词为空");

        var (status, body) = await SearchRawAsync2(keyword, offset, ct);

        if (status != 200) return SearchPage.Fail($"HTTP {status}");
        if (body.Length == 0) return SearchPage.Fail("空响应");

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            int code = root.TryGetProperty("status_code", out var sc) && sc.ValueKind == JsonValueKind.Number
                ? sc.GetInt32() : -1;
            if (code != 0) return SearchPage.Fail($"status_code={code}");

            // 风控检测：连续请求会返回 has_more=0 + data 空，并带
            // search_nil_info.search_nil_type="verify_check"。
            // 不识别的话会被误判成"没有更多结果"，用户以为搜完了。
            if (root.TryGetProperty("search_nil_info", out var nil) &&
                nil.ValueKind == JsonValueKind.Object &&
                nil.TryGetProperty("search_nil_type", out var nt) &&
                nt.ValueKind == JsonValueKind.String &&
                nt.GetString() == "verify_check")
            {
                Log?.Invoke("搜索触发风控（verify_check）");
                return SearchPage.Fail("搜索太频繁，抖音要求验证。等一两分钟再试");
            }

            var list = new List<Aweme>();
            CollectAwemeInfo(root, list);

            bool hasMore = root.TryGetProperty("has_more", out var hm) &&
                           hm.ValueKind == JsonValueKind.Number && hm.GetInt32() == 1;

            int next = root.TryGetProperty("cursor", out var cu) && cu.ValueKind == JsonValueKind.Number
                ? (int)cu.GetInt64()
                : offset + 16;

            Log?.Invoke($"搜索「{keyword}」offset={offset} → {list.Count} 条 / {body.Length} 字节");
            return new SearchPage(list, code, hasMore, next, "");
        }
        catch (JsonException ex)
        {
            Log?.Invoke("搜索响应解析失败：" + ex.Message);
            return SearchPage.Fail("响应不是合法 JSON");
        }
    }

    // ================= 请求头 =================

    /// <summary>
    /// 浏览器常用头。高风控接口缺了关键的 secsdk 头会被**静默丢弃**
    /// （点赞返回 status_code=0 但没生效、评论/详情返回空 body）。
    /// secsdk 头从 <see cref="GetExtraHeaders"/> 补。
    /// </summary>
    private void AddBrowserHeaders(HttpRequestMessage req, DouyinSession session)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", _profile.UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("sec-ch-ua",
            "\"Not=A?Brand\";v=\"99\", \"Google Chrome\";v=\"151\", \"Chromium\";v=\"151\"");
        req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
        req.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
        req.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
        req.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
        req.Headers.TryAddWithoutValidation("priority", "u=1, i");
        req.Headers.TryAddWithoutValidation("Cookie", session.CookieHeader);
    }

    /// <summary>
    /// 给写接口补 secsdk 头（浏览器真实值）。
    /// 只在点赞这类写操作上生效——读接口带上反而多一层变数。
    /// </summary>
    private void AddSecsdkHeaders(HttpRequestMessage req)
    {
        if (GetExtraHeaders?.Invoke() is not { Count: > 0 } extra) return;

        foreach (var (name, value) in extra)
        {
            if (string.IsNullOrEmpty(value)) continue;
            req.Headers.Remove(name);
            req.Headers.TryAddWithoutValidation(name, value);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _sessionGate.Dispose();
    }
}

/// <summary>搜索结果的一页。结构和推荐流的 <see cref="PagedResult"/> 不同，单独一个类型。</summary>
public sealed record SearchPage(
    IReadOnlyList<Aweme> Items, int Status, bool HasMore, int NextOffset, string Message)
{
    public static SearchPage Fail(string msg)
        => new(Array.Empty<Aweme>(), -1, false, 0, msg);

    public bool Success => Message.Length == 0;
}
