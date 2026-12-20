using System.IO;
using System.Text.Json;
using System.Windows;
using DouyinDesktop.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DouyinDesktop.App;

/// <summary>
/// 通过后台（屏幕外 WebView2）打开作者主页、点击页面自己的「关注 / 已关注」按钮。
///
/// 为什么不用纯 HTTP：`commit/follow/user/` 除了 a_bogus / csrf 还校验页面 SDK
/// 运行时生成的 `bd-ticket-guard-*` 票据和 `x-tt-session-dtrait`；
/// 自己拼的请求一律 `status_code=8 用户未登录`（2026-12-20 实测，登录本身好好的）。
/// 只能让真实页面自己去点。
///
/// 窗口定位在屏幕外、不进任务栏、不抢焦点，用完即关。
/// 一次操作约 4–8 秒（加载作者主页 + 点击 + 确认）。
/// </summary>
public static class FollowViaBrowser
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public sealed record FollowResult(bool Ok, string Message);

    /// <summary>后台关注 / 取关。必须在有 WPF Application 的进程里调用。</summary>
    public static async Task<FollowResult> SetFollowAsync(string secUid, bool follow, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(secUid)) return new FollowResult(false, "没有作者 secUid");

        await Gate.WaitAsync(ct);
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                // InvokeAsync(Func<Task<T>>) 的结果是 Task<Task<T>>，要等两次
                Task<FollowResult> inner = await dispatcher.InvokeAsync(() => CoreAsync(secUid, follow, ct));
                return await inner;
            }
            return await CoreAsync(secUid, follow, ct);
        }
        catch (Exception ex)
        {
            AppLog.Write("[关注页] 失败：" + ex);
            return new FollowResult(false, "浏览器操作失败：" + ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>页面状态：关注按钮当前文字 + 坐标 + 是否弹出登录提示。</summary>
    private static string StateScript => """
    (() => {
      try {
        const btns = [...document.querySelectorAll('button')].filter(b => {
          const r = b.getBoundingClientRect(); return r.width > 0 && r.height > 0;
        });
        const texts = btns.map(b => (b.innerText || '').trim());
        const state = texts.find(x => x === '关注' || x === '已关注' || x === '互相关注' || x === '回关') || '';
        let cx = 0, cy = 0;
        if (state) {
          const b = btns.find(b => (b.innerText || '').trim() === state);
          const r = b.getBoundingClientRect();
          cx = Math.round(r.x + r.width / 2); cy = Math.round(r.y + r.height / 2);
        }
        const needLogin = texts.some(x => x === '立即登录');
        return JSON.stringify({ state, cx, cy, needLogin });
      } catch (e) { return JSON.stringify({ err: String(e) }); }
    })()
    """;

    private static bool IsFollowedText(string s)
        => s == "已关注" || s == "互相关注" || s == "回关";

    private static async Task<FollowResult> CoreAsync(string secUid, bool follow, CancellationToken ct)
    {
        Window? host = null;
        WebView2? web = null;
        try
        {
            host = new Window
            {
                // 必须接近桌面宽度：520 宽时抖音桌面布局会把关注按钮挤到视口外（x≈854），
                // CDP 的鼠标坐标相对视口 → 点空。实测踩过（19:35 按钮坐标 854,164）。
                Width = 1280, Height = 900, Left = -32000, Top = -32000,
                ShowInTaskbar = false, WindowStyle = WindowStyle.None, ShowActivated = false,
            };
            web = new WebView2();
            host.Content = web;
            host.Show();

            var env = await CoreWebView2Environment.CreateAsync(null, DouyinPaths.WebViewDirectory,
                new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--no-sandbox --disable-gpu --mute-audio",
                });
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2!;
            core.Settings.AreDevToolsEnabled = false;

            // 和 --capture-follow 窗口保持一致：只注入、不删旧 Cookie。
            // （2026-12-20 19:40 实测 DeleteAllCookies 后再注入，页面能显示已登录，
            //   但点关注时接口回 403 并紧接着把登录态弄失效——疑似删 Cookie 破坏了
            //   ticket-guard / secsdk 的本地状态；18:06 抓包窗口"只注入不删"点关注是 200。）
            int injected = WebCookieInject.Inject(core, WebCookieInject.LoadLoginCookies());
            AppLog.Write($"[关注页] 注入 {injected} 条 Cookie");
            await Task.Delay(300);

            // 监听关注接口的响应（判断到底有没有发出去 / 服务端怎么说）
            var apiStatuses = new List<string>();
            var apiIds = new HashSet<string>();
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
                var reqR = core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
                reqR.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
                        var root = d.RootElement;
                        if (!root.TryGetProperty("request", out var rq)) return;
                        string u = rq.TryGetProperty("url", out var uu) ? uu.GetString() ?? "" : "";
                        if (!u.Contains("/commit/follow/user/", StringComparison.Ordinal)) return;
                        if (root.TryGetProperty("requestId", out var ri) && ri.ValueKind == JsonValueKind.String)
                            lock (apiIds) apiIds.Add(ri.GetString() ?? "");
                    }
                    catch { }
                };
                var respR = core.GetDevToolsProtocolEventReceiver("Network.responseReceived");
                respR.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
                        var root = d.RootElement;
                        string rid = root.TryGetProperty("requestId", out var ri) ? ri.GetString() ?? "" : "";
                        bool ours;
                        lock (apiIds) ours = apiIds.Contains(rid);
                        if (!ours) return;
                        int st = root.GetProperty("response").GetProperty("status").GetInt32();
                        string mth = root.TryGetProperty("response", out var rsp) && rsp.TryGetProperty("url", out var ru)
                            ? ru.GetString() ?? "" : "";
                        string note = $"HTTP {st}";
                        lock (apiStatuses) apiStatuses.Add(note);
                        AppLog.Write($"[关注页] 关注接口响应 {note}");
                    }
                    catch { }
                };
            }
            catch { }

            // 导航到作者主页
            var nav = new TaskCompletionSource<bool>();
            void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs e) => nav.TrySetResult(e.IsSuccess);
            core.NavigationCompleted += OnNav;
            core.Navigate($"https://www.douyin.com/user/{secUid}");
            await Task.WhenAny(nav.Task, Task.Delay(TimeSpan.FromSeconds(18)));
            core.NavigationCompleted -= OnNav;

            // 等页面渲染出关注按钮（最多 15 秒）；SPA 刷新不会再触发 NavigationCompleted，只能轮询
            string state = "";
            bool needLogin = false;
            int cx = 0, cy = 0;
            for (int i = 0; i < 30; i++)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(500);
                string raw;
                try { raw = await core.ExecuteScriptAsync(StateScript); }
                catch { continue; }

                try
                {
                    string inner = JsonSerializer.Deserialize<string>(raw) ?? raw;
                    using var doc = JsonDocument.Parse(inner);
                    var r = doc.RootElement;
                    state = r.TryGetProperty("state", out var st) ? st.GetString() ?? "" : "";
                    needLogin = r.TryGetProperty("needLogin", out var nl) && nl.ValueKind == JsonValueKind.True;
                    cx = r.TryGetProperty("cx", out var xx) ? xx.GetInt32() : 0;
                    cy = r.TryGetProperty("cy", out var yy) ? yy.GetInt32() : 0;
                    if (state.Length > 0) break;
                }
                catch { }
            }

            if (state.Length == 0)
            {
                string msg = needLogin ? "页面显示未登录（登录态可能已失效）" : "没找到关注按钮（页面没加载出来或被验证码拦住）";
                AppLog.Write($"[关注页] 放弃：{msg}");
                return new FollowResult(false, msg);
            }

            AppLog.Write($"[关注页] 状态={state} needLogin={needLogin}");
            bool currentlyFollowed = IsFollowedText(state);
            if (currentlyFollowed == follow)
            {
                AppLog.Write($"[关注页] 已经是目标状态（{state}），不用操作");
                return new FollowResult(true, follow ? "已经是关注状态" : "已经是未关注状态");
            }

            // 滚动到可见 + 重新量坐标（页面布局在窗口大小不同时按钮位置也会变）
            string pre = await core.ExecuteScriptAsync(@"
(() => {
  try {
    const b = [...document.querySelectorAll('button')].find(b => {
      const r = b.getBoundingClientRect();
      return r.width > 0 && r.height > 0 && ['关注','已关注','互相关注','回关'].includes((b.innerText||'').trim());
    });
    if (!b) return JSON.stringify({ ok:false });
    b.scrollIntoView({ block: 'center', inline: 'center' });
    const r = b.getBoundingClientRect();
    return JSON.stringify({ ok:true, x: Math.round(r.x + r.width/2), y: Math.round(r.y + r.height/2),
                            vw: document.documentElement.clientWidth, vh: document.documentElement.clientHeight });
  } catch(e) { return JSON.stringify({ ok:false, err:String(e) }); }
})()");
            string preInner = JsonSerializer.Deserialize<string>(pre) ?? pre;
            using (var pd = JsonDocument.Parse(preInner))
            {
                if (pd.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                {
                    cx = pd.RootElement.GetProperty("x").GetInt32();
                    cy = pd.RootElement.GetProperty("y").GetInt32();
                    AppLog.Write($"[关注页] 当前={state}，目标={(follow ? "关注" : "取关")}，点击 ({cx},{cy}) " +
                                 $"视口 {pd.RootElement.GetProperty("vw")}x{pd.RootElement.GetProperty("vh")}");
                }
                else
                {
                    AppLog.Write("[关注页] 找不到按钮（滚动态）：" + preInner);
                }
            }
            // 诊断：点之前装监听、看坐标处是什么元素
            try
            {
                await core.ExecuteScriptAsync(@"
(() => {
  window.__clicks = [];
  window.addEventListener('click', e => window.__clicks.push({
    tag: e.target && e.target.tagName, cls: String((e.target && e.target.className) || '').slice(0, 60),
    trusted: e.isTrusted, x: e.clientX, y: e.clientY
  }), true);
})()");
                string hit = await core.ExecuteScriptAsync($@"
(() => {{
  const e = document.elementFromPoint({cx}, {cy});
  return JSON.stringify({{ tag: e ? e.tagName : null, cls: e ? String(e.className||'').slice(0,60) : '',
                         txt: e ? (e.innerText||'').trim().slice(0,20) : '', dpr: window.devicePixelRatio }});
}})()");
                AppLog.Write("[关注页] 点击点元素：" + (JsonSerializer.Deserialize<string>(hit) ?? hit));
            }
            catch { }

            await CdpClickAsync(core, cx, cy);

            try
            {
                await Task.Delay(300);
                string got = await core.ExecuteScriptAsync("JSON.stringify(window.__clicks || [])");
                AppLog.Write("[关注页] 页面收到的 click：" + (JsonSerializer.Deserialize<string>(got) ?? got));
            }
            catch { }

            // 取关：点「已关注」后有的版本会弹一个小菜单，里面有「取消关注」——再点一次
            if (!follow)
            {
                await Task.Delay(700);
                var cancel = await FindCancelPopupAsync(core);
                if (cancel is { } c)
                {
                    AppLog.Write($"[关注页] 点弹出菜单「取消关注」({c.X},{c.Y})");
                    await CdpClickAsync(core, c.X, c.Y);
                }
            }

            // 等状态变化（最多 5 秒）
            bool ok = false;
            string finalState = state;
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(500);
                try
                {
                    string raw = await core.ExecuteScriptAsync(StateScript);
                    string inner = JsonSerializer.Deserialize<string>(raw) ?? raw;
                    using var doc = JsonDocument.Parse(inner);
                    finalState = doc.RootElement.TryGetProperty("state", out var st) ? st.GetString() ?? "" : "";
                    if (finalState.Length > 0 && IsFollowedText(finalState) == follow)
                    {
                        ok = true;
                        break;
                    }
                }
                catch { }
            }

            if (!ok)
            {
                try
                {
                    string diag = await core.ExecuteScriptAsync(@"
(() => { try {
  const bs = [...document.querySelectorAll('button')].filter(b => b.getBoundingClientRect().width > 0)
    .map(b => (b.innerText || '').trim()).filter(Boolean).slice(0, 25);
  const body = (document.body ? document.body.innerText : '').replace(/\n/g, ' ').slice(0, 260);
  const dlg = [...document.querySelectorAll('div,span,button')].filter(e => {
    const r = e.getBoundingClientRect();
    const t = (e.innerText || '').trim();
    return r.width > 0 && r.height > 0 && t.length < 14 && /验证|取消关注|确定|登录|异常/.test(t);
  }).map(e => (e.innerText || '').trim()).slice(0, 10);
  return JSON.stringify({ bs, dlg, body });
} catch(e) { return JSON.stringify({ err: String(e) }); } })()");
                    AppLog.Write("[关注页] 失败现场：" + (JsonSerializer.Deserialize<string>(diag) ?? diag));
                }
                catch { }
            }
            string apiSummary = string.Join(",", apiStatuses);
            AppLog.Write($"[关注页] 完成：状态 {state} → {finalState}，api=[{apiSummary}]，ok={ok}");
            if (ok) return new FollowResult(true, follow ? "已关注" : "已取消关注");
            if (apiStatuses.Any(x => x.Contains("403"))) return new FollowResult(false, "被风控拦了（HTTP 403），稍后再试");
            return new FollowResult(false, $"操作没生效（按钮状态还是「{finalState}」）");
        }
        finally
        {
            try { host?.Close(); } catch { }
        }
    }

    private static async Task CdpClickAsync(CoreWebView2 core, int x, int y)
    {
        foreach (string ty in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
        {
            string pjson = JsonSerializer.Serialize(new
            {
                type = ty, x, y,
                button = ty == "mouseMoved" ? "none" : "left",
                buttons = ty == "mousePressed" ? 1 : 0,
                clickCount = ty == "mouseMoved" ? 0 : 1,
            });
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", pjson);
            await Task.Delay(90);
        }
    }

    /// <summary>找弹出来的「取消关注」菜单项坐标（没有就返回 null）。</summary>
    private static async Task<(int X, int Y)?> FindCancelPopupAsync(CoreWebView2 core)
    {
        const string js = """
        (() => {
          try {
            const els = [...document.querySelectorAll('div, span, button, li')].filter(e => {
              const r = e.getBoundingClientRect();
              return r.width > 0 && r.height > 0 && (e.innerText || '').trim() === '取消关注';
            });
            if (!els.length) return JSON.stringify({ ok: false });
            const r = els[els.length - 1].getBoundingClientRect();
            return JSON.stringify({ ok: true, x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) });
          } catch(e) { return JSON.stringify({ ok: false }); }
        })()
        """;
        try
        {
            string raw = await core.ExecuteScriptAsync(js);
            string inner = JsonSerializer.Deserialize<string>(raw) ?? raw;
            using var doc = JsonDocument.Parse(inner);
            if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return (doc.RootElement.GetProperty("x").GetInt32(), doc.RootElement.GetProperty("y").GetInt32());
        }
        catch { }
        return null;
    }
}
