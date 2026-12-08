using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DouyinDesktop.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DouyinDesktop.App;

/// <summary>
/// 抓浏览器"收藏"页发出的全部 `/aweme/v1/web/` 请求。
///
/// 为什么需要：`collects/list` 只返回自建的 1 个夹子，**没有"默认收藏夹"**，
/// 而手机端明明有。要么默认夹子走了另一条接口，要么需要额外参数。
/// 靠猜没用，看浏览器到底请求了什么。
///
/// 用法：DouyinDesktop.exe --capture-collect
/// 窗口里等收藏页出来，点一下「默认收藏夹」和各个夹子，然后点上方按钮。
/// 结果存 data\collect-capture.json
/// </summary>
public static class CollectCapture
{
    private static readonly string OutPath =
        Path.Combine(DouyinPaths.DataDirectory, "collect-capture.json");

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
        var capturedUrls = new HashSet<string>(StringComparer.Ordinal);
        var done = new TaskCompletionSource<bool>();
        Window? host = null;
        TextBlock? hint = null;

        bool TryAdd(string uri, string method, Dictionary<string, string> headers, string path)
        {
            if (!capturedUrls.Add(uri)) return false;
            captured.Add(new { url = uri, method, headers });
            AppLog.Write($"[抓收藏] 第 {captured.Count} 条：{path}");
            return true;
        }

        void Save()
        {
            if (captured.Count == 0)
            {
                AppLog.Write($"[抓收藏] 一条都没抓到。页面发过的接口（{seenPaths.Count} 个）：" +
                             string.Join(" | ", seenPaths.Take(30)));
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

                AppLog.Write($"[抓收藏] 抓到 {captured.Count} 条请求，已存 {OutPath}");
            }
            catch (Exception ex)
            {
                AppLog.Write("[抓收藏] 保存失败：" + ex.Message);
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
                Text = "等「收藏」页出来 → 点一下「默认收藏夹」和每个夹子 → 点右边按钮",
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
                Title = "抖音收藏抓包 — 操作完点上方按钮",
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

            // 浏览器默认是游客态（sessionid 是会话 Cookie，进程重启就丢），
            // 不注入的话收藏页是空的，什么请求都不会发。
            int injected = WebCookieInject.Inject(core, WebCookieInject.LoadLoginCookies());
            AppLog.Write($"[抓收藏] 已注入 {injected} 条登录 Cookie");

            core.ProcessFailed += (_, e) =>
                AppLog.Write($"[抓收藏] WebView2 进程失败：{e.ProcessFailedKind}");

            core.NavigationCompleted += (_, e) =>
                AppLog.Write($"[抓收藏] 导航完成：{(e.IsSuccess ? "成功" : "失败 " + e.WebErrorStatus)}");

            // 收藏页会发 collects/list、collects/video/list，
            // 也可能发别的（favorite / listcollection）。全部记下来，看路径就能判断。
            core.AddWebResourceRequestedFilter("*aweme/v1/web/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                string uri = e.Request.Uri;
                int q = uri.IndexOf('?');
                string path = q < 0 ? uri : uri[..q];
                if (!seenPaths.Contains(path)) seenPaths.Add(path);

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in e.Request.Headers) headers[h.Key] = h.Value;

                if (TryAdd(uri, e.Request.Method, headers, path))
                {
                    try { hint.Text = $"已抓到 {captured.Count} 条请求，可以点右边按钮结束了"; }
                    catch { }
                }
            };

            // CDP 兜底：WebResourceRequested 抓不到 worker / service worker 的请求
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
                        if (!req.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String) return;

                        string uri = u.GetString() ?? "";
                        if (!uri.Contains("aweme/v1/web/", StringComparison.Ordinal)) return;

                        string path;
                        try { path = new Uri(uri).AbsolutePath; } catch { return; }
                        if (!seenPaths.Contains(path)) seenPaths.Add(path);

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (req.TryGetProperty("headers", out var hs) && hs.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var h in hs.EnumerateObject())
                                if (h.Value.ValueKind == JsonValueKind.String)
                                    headers[h.Name] = h.Value.GetString() ?? "";
                        }

                        string method = req.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                            ? m.GetString() ?? "GET" : "GET";

                        TryAdd(uri, method, headers, path);
                    }
                    catch { }
                };
            }
            catch (Exception ex)
            {
                AppLog.Write("[抓收藏] CDP 挂载失败（不影响 WebResourceRequested）：" + ex.Message);
            }

            core.Navigate("https://www.douyin.com/user/self?showTab=collection");
            AppLog.Write("[抓收藏] 已导航到收藏页");

            await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
            return captured.Count > 0;
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓收藏] 失败：" + ex);
            return false;
        }
        finally
        {
            try { host?.Close(); } catch { }
        }
    }
}
