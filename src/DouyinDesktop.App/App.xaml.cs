using System.IO;
using System.Windows;
using System.Windows.Threading;
using DouyinDesktop.Core;

namespace DouyinDesktop.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 任何没接住的异常都弹出来，而不是让窗口静默消失
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ShowFatal(ex);
        };

        // 后台 Task 的异常默认是**静默吞掉**的（.NET 4.5+ 不崩进程），
        // 预取、弹幕这些跑在 Task.Run 里的逻辑出问题会完全没有痕迹。
        // 记一笔日志，至少排查时有据可查。
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Write("后台任务异常：" + args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);

        // --dump-cookies：把内置浏览器当前的 douyin.com Cookie 写到 data\cookies-current.txt
        // 用途：探针 / 排查时同步登录态——session.json 里的快照可能比浏览器旧
        if (e.Args.Contains("--dump-cookies"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunDumpCookies();
            return;
        }

        // --follow-test=<secUid>[,0|1]：屏幕外跑一次关注/取关（开发验证用）
        if (e.Args.FirstOrDefault(a => a.StartsWith("--follow-test=", StringComparison.Ordinal)) is { } ft)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunFollowTest(ft["--follow-test=".Length..]);
            return;
        }

        // --capture-follow：抓浏览器"点关注"发出的请求（含表单 body）
        if (e.Args.Contains("--capture-follow"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunCaptureFollow();
            return;
        }

        // --capture-collect：打开收藏页抓全部请求（找"默认收藏夹"到底走哪条接口）
        if (e.Args.Contains("--capture-collect"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunCaptureCollect();
            return;
        }

        // --capture-headers：只在屏幕外跑一次"抓 secsdk 头"，抓完退出。
        // 用来验证点赞所需的 x-tt-session-dtrait 能不能拿到，不启动主界面。
        if (e.Args.Contains("--capture-headers"))
        {
            RunCaptureHeaders();
            return;
        }

        // --capture-fav：屏幕外打开自己的主页（喜欢 tab），抓 favorite 请求 + sec_uid
        if (e.Args.Contains("--capture-fav"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunCaptureFav();
            return;
        }

        // --capture-search=关键词：屏幕外打开搜索页，抓真实搜索请求（URL + 全部头）
        if (e.Args.FirstOrDefault(a => a.StartsWith("--capture-search=", StringComparison.Ordinal)) is { } cs)
        {
            // 抓包窗口不是 MainWindow，默认的 OnLastWindowClose 会让它一关就整个应用退出
            // （表现就是"窗口闪退"）。改成显式退出，由 RunCaptureSearch 自己 Shutdown。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RunCaptureSearch(cs["--capture-search=".Length..]);
            return;
        }

        // --diagnose：只开诊断窗口，不启动主界面
        // --settings：只开设置窗口（调界面时用，不用先起播放器）
        // （StartupUri 已在 App.xaml 里去掉，否则会两个窗口一起开）
        Window win = e.Args.Contains("--diagnose")
            ? new DiagnoseWindow()
            : e.Args.FirstOrDefault(a => a.StartsWith("--webtest=", StringComparison.Ordinal)) is { } wt
                ? new WebTestWindow(wt["--webtest=".Length..])
            : e.Args.Contains("--settings")
                ? new SettingsWindow(KeyMap.Load(), AppSettings.Load(),
                    DouyinDesktop.Core.Api.DouyinClient.Create(),
                    () => Task.FromResult(false), () => { })
                : new MainWindow();

        MainWindow = win;
        win.Show();
    }

    /// <summary>把内置浏览器当前的 Cookie 存成文本，供探针 / 排查使用。</summary>
    private async void RunDumpCookies()
    {
        try
        {
            string? cookies = await WebCookieSync.ReadAsync();
            if (string.IsNullOrEmpty(cookies))
            {
                AppLog.Write("dump-cookies：没读到 Cookie");
            }
            else
            {
                string path = Path.Combine(DouyinPaths.DataDirectory, "cookies-current.txt");
                File.WriteAllText(path, cookies);
                AppLog.Write($"dump-cookies：{cookies.Length} 字节 → {path}，" +
                             $"含 sessionid={cookies.Contains("sessionid=")}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("dump-cookies 失败：" + ex);
        }
        finally
        {
            Shutdown();
        }
    }

    private async void RunFollowTest(string spec)
    {
        try
        {
            string[] parts = spec.Split(',');
            bool follow = parts.Length > 1 && parts[1] == "1";
            AppLog.Write($"[关注测试] {parts[0]} follow={follow}");
            var r = await FollowViaBrowser.SetFollowAsync(parts[0], follow);
            AppLog.Write($"[关注测试] 结果 ok={r.Ok} msg={r.Message}");
        }
        catch (Exception ex) { AppLog.Write("[关注测试] 异常：" + ex); }
        finally { Shutdown(); }
    }

    /// <summary>抓"点关注"请求：打开抖音首页，用户点视频 → 点关注 → 完成。</summary>
    private async void RunCaptureFollow()
    {
        try
        {
            AppLog.Write("[抓关注] 开始");
            bool ok = await FollowCapture.CaptureAsync();
            AppLog.Write(ok ? "[抓关注] 完成" : "[抓关注] 失败");
            Shutdown(ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓关注] 异常：" + ex);
            Shutdown(1);
        }
    }

    /// <summary>打开收藏页，抓浏览器发出的全部 aweme/v1/web 请求。</summary>
    private async void RunCaptureCollect()
    {
        try
        {
            AppLog.Write("[抓收藏] 开始");
            bool ok = await CollectCapture.CaptureAsync();
            AppLog.Write(ok ? "[抓收藏] 完成" : "[抓收藏] 失败");
            Shutdown(ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓收藏] 异常：" + ex);
            Shutdown(1);
        }
    }

    /// <summary>屏幕外打开自己的主页，抓喜欢接口 + 自己的 sec_uid。</summary>
    private async void RunCaptureFav()
    {
        try
        {
            AppLog.Write("[喜欢] 开始抓取");
            bool ok = await FavoriteFetcher.CaptureAsync();
            AppLog.Write(ok ? "[喜欢] 完成" : "[喜欢] 失败");
            Shutdown(ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            AppLog.Write("[喜欢] 异常：" + ex);
            Shutdown(1);
        }
    }

    /// <summary>屏幕外打开一次搜索页，抓真实搜索请求。</summary>
    private async void RunCaptureSearch(string keyword)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) keyword = "美女";

            AppLog.Write($"[抓搜索] 开始，关键词 {keyword}");
            bool ok = await SearchCapture.CaptureAsync(keyword);
            AppLog.Write(ok ? "[抓搜索] 完成" : "[抓搜索] 失败");
            Shutdown(ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓搜索] 异常：" + ex);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 用最近一次现场里的作品 id，在屏幕外打开一次作品页，把 secsdk 头抄下来。
    /// 窗口位置在 -32000，不进任务栏，用户看不到。
    /// </summary>
    private async void RunCaptureHeaders()
    {
        try
        {
            var snap = DouyinDesktop.Core.LastSession.Load();
            string id = snap?.Items.FirstOrDefault(x => x.IsPlayable)?.Id ?? "";

            if (id.Length == 0)
            {
                AppLog.Write("[抓头] 没有可用的作品 id（先正常用一次程序，或者直接开一次评论）");
                Shutdown(1);
                return;
            }

            AppLog.Write($"[抓头] 用作品 {id} 抓 secsdk 头");
            bool ok = await TemplateFetcher.CaptureAsync(id, 15);
            AppLog.Write(ok ? "[抓头] 完成" : "[抓头] 失败");
            Shutdown(ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            AppLog.Write("[抓头] 异常：" + ex);
            Shutdown(1);
        }
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ShowFatal(e.Exception);
        e.Handled = true;
    }

    private static void ShowFatal(Exception ex)
    {
        AppLog.Write("未处理异常：" + ex);
        MessageBox.Show(ex.ToString(), "出错了", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
