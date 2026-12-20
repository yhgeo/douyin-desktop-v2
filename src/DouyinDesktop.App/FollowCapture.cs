using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DouyinDesktop.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DouyinDesktop.App;

/// <summary>
/// 抓浏览器里"点关注"发出的请求（URL、方法、头、表单 body）。
///
/// 为什么需要：`/aweme/v1/web/commit/follow/user/` 这条路径是 2026-12-20
/// 用无效 sec_uid 逐条试出来的（其余候选全是 404 Janus），但当时登录态失效
/// （`profile/self` 回 8），没法验证参数/头到底对不对。
/// 登录恢复后再点一次关注若不对，就用这个抓一次真实请求。
///
/// 用法：DouyinDesktop.exe --capture-follow
///   窗口里：打开任意视频 → 作者旁边点「关注」
///   （如果显示「已关注」，先点它取消、再点关注，能同时抓到关注和取关两个）
///   然后点上方「完成抓包并退出」。
/// 产物：data\follow-capture.json
/// </summary>
public static class FollowCapture
{
    private static readonly string OutPath =
        Path.Combine(DouyinPaths.DataDirectory, "follow-capture.json");

    private static bool IsFollowPath(string path)
        => path.Contains("/aweme/v1/web/commit/follow", StringComparison.OrdinalIgnoreCase)
           || path.Contains("/aweme/v1/web/user/follow", StringComparison.OrdinalIgnoreCase)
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

        var captured = new List<object>();
        var seenPaths = new List<string>();
        var capturedKeys = new HashSet<string>(StringComparer.Ordinal);
        var done = new TaskCompletionSource<bool>();
        Window? host = null;
        TextBlock? hint = null;

        bool TryAdd(string uri, string method, Dictionary<string, string> headers,
                    string path, string postData)
        {
            // 同一个 URL 可能被 CDP 和 WebResourceRequested 各报一遍，按 URL + body 去重
            string key = uri + "|" + postData;
            if (!capturedKeys.Add(key)) return false;
            captured.Add(new { url = uri, method, headers, postData });
            AppLog.Write($"[抓关注] 第 {captured.Count} 条：{method} {path} body={postData.Length} 字节");
            return true;
        }

        void Save()
        {
            if (captured.Count == 0)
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
                    requests = captured,
                }, new JsonSerializerOptions { WriteIndented = true }));

                AppLog.Write($"[抓关注] 抓到 {captured.Count} 条请求，已存 {OutPath}");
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
                Text = "在下面打开任意视频 → 点作者旁边的「关注」（已关注的先点一下取消、再点关注）→ 然后点右边按钮",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Foreground = System.Windows.Media.Brushes.Gainsboro,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 720,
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
                done.TrySetResult(captured.Count > 0);
            };

            if (Application.Current is not null) Application.Current.MainWindow = host;

            host.Show();
            host.Activate();

            var env = await CoreWebView2Environment.CreateAsync(null, dir,
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--no-sandbox --disable-gpu" });
            await web.EnsureCoreWebView2Async(env);

            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;

            int injected = WebCookieInject.Inject(core, WebCookieInject.LoadLoginCookies());
            AppLog.Write($"[抓关注] 已注入 {injected} 条登录 Cookie");

            core.ProcessFailed += (_, e) =>
                AppLog.Write($"[抓关注] WebView2 进程失败：{e.ProcessFailedKind}");

            core.NavigationCompleted += (_, e) =>
                AppLog.Write($"[抓关注] 导航完成：{(e.IsSuccess ? "成功" : "失败 " + e.WebErrorStatus)}");

            // 兜底通道：页面发的任何 /aweme/v1/web/ 都记下路径，抓不到时能看出它到底走了哪条
            core.AddWebResourceRequestedFilter("*aweme/v1/web/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                string uri = e.Request.Uri;
                int q = uri.IndexOf('?');
                string path = q < 0 ? uri : uri[..q];
                if (!seenPaths.Contains(path)) seenPaths.Add(path);
                if (!IsFollowPath(path)) return;

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in e.Request.Headers) headers[h.Key] = h.Value;

                if (TryAdd(uri, e.Request.Method, headers, path, ""))
                {
                    try { hint.Text = $"已抓到 {captured.Count} 条关注请求，可以点右边按钮结束了"; }
                    catch { }
                }
            };

            // 主通道：CDP 能拿到 postData（表单 body）——WebResourceRequested 拿不到
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
                var netReceiver = core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
                netReceiver.DevToolsProtocolEventReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                        if (!doc.RootElement.TryGetProperty("request", out var req)) return;

                        string type = "";
                        if (doc.RootElement.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String)
                            type = tp.GetString() ?? "";

                        if (!req.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String) return;
                        string uri = u.GetString() ?? "";

                        string path;
                        try { path = new Uri(uri).AbsolutePath; } catch { return; }
                        if (!seenPaths.Contains(path)) seenPaths.Add(path);
                        if (!IsFollowPath(path)) return;

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (req.TryGetProperty("headers", out var hs) && hs.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var h in hs.EnumerateObject())
                                if (h.Value.ValueKind == JsonValueKind.String)
                                    headers[h.Name] = h.Value.GetString() ?? "";
                        }

                        string method = req.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                            ? m.GetString() ?? "GET" : "GET";

                        string postData = req.TryGetProperty("postData", out var pd) && pd.ValueKind == JsonValueKind.String
                            ? pd.GetString() ?? "" : "";

                        if (TryAdd(uri, method, headers, path, postData))
                        {
                            try
                            {
                                hint.Text = $"已抓到 {captured.Count} 条关注请求（{type}），可以点右边按钮结束了";
                            }
                            catch { }
                        }
                    }
                    catch { }
                };
            }
            catch (Exception ex)
            {
                AppLog.Write("[抓关注] CDP 挂载失败（不影响 WebResourceRequested）：" + ex.Message);
            }

            // 打开首页：用户自己点一个视频进去 → 点作者旁边的关注
            core.Navigate("https://www.douyin.com/");
            AppLog.Write("[抓关注] 已导航到抖音首页");

            await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
            return captured.Count > 0;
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
