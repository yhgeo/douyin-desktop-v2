using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DouyinDesktop.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DouyinDesktop.App;

/// <summary>
/// 抓浏览器"点关注 / 取关"发出的真实请求：URL、方法、全部请求头、表单 body、
/// 以及服务端返回的状态码和响应体。
///
/// 为什么要抓：`/aweme/v1/web/commit/follow/user/` 的路径确定存在，但我们自己拼的
/// POST 请求被服务端回 403，而且紧接着账号登录态就被作废（2026-12-20 实测）。
/// 说明请求格式和浏览器不一致 —— 得看真实的那一条长什么样。
///
/// 用法：DouyinDesktop.exe --capture-follow
///   窗口里：未登录就先扫码登录 → 打开任意视频 → 点作者旁「关注」
///   （已关注就先点「已关注」取消、再点关注，两种请求都能抓到）
///   → 点上方「完成抓包并退出」
/// 产物：data\follow-capture.json
/// </summary>
public static class FollowCapture
{
    private static readonly string OutPath =
        Path.Combine(DouyinPaths.DataDirectory, "follow-capture.json");

    private sealed class Entry
    {
        public string Url { get; set; } = "";
        public string Method { get; set; } = "";
        public Dictionary<string, string> Headers { get; set; } = new();
        public string PostData { get; set; } = "";
        public int Status { get; set; }
        public string ResponseBody { get; set; } = "";
    }

    /// <summary>只认关注相关的路径（提交关注 / 关系链），别的接口不记。</summary>
    private static bool IsFollowPath(string path)
        => path.Contains("/aweme/v1/web/commit/follow", StringComparison.OrdinalIgnoreCase)
           || path.Contains("/aweme/v1/web/follow/", StringComparison.OrdinalIgnoreCase)
           || path.Contains("/aweme/v1/web/relation/follow", StringComparison.OrdinalIgnoreCase);

    public static async Task<bool> CaptureAsync(int timeoutSeconds = 300)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            Task<bool> inner = await dispatcher.InvokeAsync(() => CaptureAsync(timeoutSeconds));
            return await inner;
        }

        return await CaptureCoreAsync(timeoutSeconds);
    }

    private static async Task<bool> CaptureCoreAsync(int timeoutSeconds)
    {
        string dir = DouyinPaths.WebViewDirectory;
        Directory.CreateDirectory(dir);

        var entries = new List<Entry>();
        var byRequestId = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var seenPaths = new List<string>();
        var done = new TaskCompletionSource<bool>();
        Window? host = null;
        TextBlock? hint = null;

        void Save()
        {
            if (entries.Count == 0)
            {
                AppLog.Write($"[抓关注] 一条都没抓到。页面发过的接口（{seenPaths.Count} 个）：" +
                             string.Join(" | ", seenPaths.Take(40)));
                return;
            }

            try
            {
                Directory.CreateDirectory(DouyinPaths.DataDirectory);
                File.WriteAllText(OutPath, JsonSerializer.Serialize(new
                {
                    capturedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    requests = entries,
                }, new JsonSerializerOptions { WriteIndented = true }));

                AppLog.Write($"[抓关注] 抓到 {entries.Count} 条请求，已存 {OutPath}");
            }
            catch (Exception ex)
            {
                AppLog.Write("[抓关注] 保存失败：" + ex.Message);
            }
        }

        try
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(12, 10, 12, 10),
            };

            hint = new TextBlock
            {
                Text = "① 页面若要求登录，先扫码登录；② 打开任意视频；③ 点作者旁「关注」（已关注就先点已关注取消，再点一次关注）；④ 抓到了就点右边按钮",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Foreground = System.Windows.Media.Brushes.Gainsboro,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 760,
            };
            bar.Children.Add(hint);

            var finish = new Button
            {
                Content = "完成抓包并退出",
                Padding = new Thickness(16, 6, 16, 6),
                Margin = new Thickness(18, 0, 0, 0),
                FontSize = 13,
            };
            finish.Click += (_, _) => host?.Close();
            bar.Children.Add(finish);

            Grid.SetRow(bar, 0);
            grid.Children.Add(bar);

            var web = new WebView2();
            Grid.SetRow(web, 1);
            grid.Children.Add(web);

            var work = SystemParameters.WorkArea;
            const double w = 1280, h = 860;

            host = new Window
            {
                Width = w,
                Height = h,
                Left = work.Left + (work.Width - w) / 2,
                Top = work.Top + (work.Height - h) / 2,
                Title = "抖音关注抓包 — 操作完点上方按钮",
                Background = System.Windows.Media.Brushes.Black,
                Content = grid,
                WindowStartupLocation = WindowStartupLocation.Manual,
                WindowState = WindowState.Normal,
                ShowInTaskbar = true,
            };

            host.Closed += (_, _) =>
            {
                Save();
                done.TrySetResult(entries.Count > 0);
            };

            if (Application.Current is not null) Application.Current.MainWindow = host;

            host.Show();
            host.Activate();

            var env = await CoreWebView2Environment.CreateAsync(null, dir,
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--no-sandbox --disable-gpu" });
            await web.EnsureCoreWebView2Async(env);

            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;

            // sessionid 是会话 Cookie，进程重启就丢；不从 session.json 注入的话页面可能是游客态。
            // 如果 session.json 里那份已失效，用户可以在页面里重新扫码登录。
            int injected = WebCookieInject.Inject(core, WebCookieInject.LoadLoginCookies());
            AppLog.Write($"[抓关注] 已注入 {injected} 条登录 Cookie");

            core.ProcessFailed += (_, e) =>
                AppLog.Write($"[抓关注] WebView2 进程失败：{e.ProcessFailedKind}");

            core.NavigationCompleted += (_, e) =>
                AppLog.Write($"[抓关注] 导航完成：{(e.IsSuccess ? "成功" : "失败 " + e.WebErrorStatus)}");

            // 兜底通道：记录页面发过的所有 aweme/v1/web 路径，抓不到时能看它到底走了哪条
            core.AddWebResourceRequestedFilter("*aweme/v1/web/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                string uri = e.Request.Uri;
                int q = uri.IndexOf('?');
                string path = q < 0 ? uri : uri[..q];
                if (!seenPaths.Contains(path)) seenPaths.Add(path);
            };

            // 主通道 CDP：能拿到 postData（表单 body）和响应
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");

                var reqReceiver = core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
                reqReceiver.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("request", out var req)) return;
                        if (!req.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String) return;

                        string uri = u.GetString() ?? "";
                        string path;
                        try { path = new Uri(uri).AbsolutePath; } catch { return; }
                        if (!seenPaths.Contains(path)) seenPaths.Add(path);
                        if (!IsFollowPath(path)) return;

                        var entry = new Entry
                        {
                            Url = uri,
                            Method = req.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                                ? m.GetString() ?? "GET" : "GET",
                            PostData = req.TryGetProperty("postData", out var pd) && pd.ValueKind == JsonValueKind.String
                                ? pd.GetString() ?? "" : "",
                        };

                        if (req.TryGetProperty("headers", out var hs) && hs.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var h in hs.EnumerateObject())
                                if (h.Value.ValueKind == JsonValueKind.String)
                                    entry.Headers[h.Name] = h.Value.GetString() ?? "";
                        }

                        entries.Add(entry);

                        if (root.TryGetProperty("requestId", out var rid) && rid.ValueKind == JsonValueKind.String)
                            byRequestId[rid.GetString() ?? ""] = entry;

                        AppLog.Write($"[抓关注] 抓到第 {entries.Count} 条：{entry.Method} {path} body={entry.PostData.Length}B");
                        try { hint.Text = $"已抓到 {entries.Count} 条关注请求（{entry.Method}），可以点右边按钮结束了"; }
                        catch { }
                    }
                    catch { }
                };

                var respReceiver = core.GetDevToolsProtocolEventReceiver("Network.responseReceived");
                respReceiver.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("requestId", out var rid) || rid.ValueKind != JsonValueKind.String) return;
                        if (!byRequestId.TryGetValue(rid.GetString() ?? "", out var entry)) return;
                        if (!root.TryGetProperty("response", out var resp)) return;

                        if (resp.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number)
                            entry.Status = st.GetInt32();

                        AppLog.Write($"[抓关注] 响应 {entry.Method} → HTTP {entry.Status}");
                    }
                    catch { }
                };

                var finishedReceiver = core.GetDevToolsProtocolEventReceiver("Network.loadingFinished");
                finishedReceiver.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("requestId", out var rid) || rid.ValueKind != JsonValueKind.String) return;

                        string id = rid.GetString() ?? "";
                        if (!byRequestId.TryGetValue(id, out var entry)) return;

                        // 响应体要异步取；取不到不影响主记录
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                string bodyJson = await core.CallDevToolsProtocolMethodAsync(
                                    "Network.getResponseBody",
                                    JsonSerializer.Serialize(new { requestId = id }));
                                using var bdoc = JsonDocument.Parse(bodyJson);
                                if (bdoc.RootElement.TryGetProperty("body", out var bd) &&
                                    bd.ValueKind == JsonValueKind.String)
                                {
                                    entry.ResponseBody = bd.GetString() ?? "";
                                    AppLog.Write($"[抓关注] 响应体 {entry.ResponseBody.Length} 字节：" +
                                                 entry.ResponseBody[..Math.Min(160, entry.ResponseBody.Length)]);
                                }
                            }
                            catch { }
                        });
                    }
                    catch { }
                };
            }
            catch (Exception ex)
            {
                AppLog.Write("[抓关注] CDP 挂载失败（不影响路径记录）：" + ex.Message);
            }

            core.Navigate("https://www.douyin.com/");
            AppLog.Write("[抓关注] 已导航到抖音首页");

            await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
            return entries.Count > 0;
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓关注] 失败：" + ex);
            return false;
        }
        finally
        {
            try { host?.Close(); } catch { }
        }
    }
}
