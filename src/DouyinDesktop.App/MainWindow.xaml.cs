using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DouyinDesktop.Core;
using DouyinDesktop.Core.Api;
using DouyinDesktop.Core.Models;
using DouyinDesktop.Player;

namespace DouyinDesktop.App;

public partial class MainWindow : Window
{
    private readonly DouyinClient _client = DouyinClient.Create();
    private readonly VideoStreamProxy _proxy = VideoStreamProxy.Start(cache: PrefetchCache.TryOpen());

    /// <summary>这次启动是「接着上次看」恢复出来的，还没成功播过一条。</summary>
    private bool _restoredSession;
    private DateTime _lastSessionSave = DateTime.MinValue;
    private int _sessionSaving;
    private readonly KeyMap _keyMap = KeyMap.Load();
    private readonly AppSettings _settings = AppSettings.Load();
    /// <summary>
    /// 一个信息流的状态：列表、已展示过的 id、当前看到第几条。
    /// 推荐 / 关注 / 作者主页各存一份，切换时互不影响。
    /// </summary>
    private sealed class FeedContext
    {
        public List<Aweme> Items { get; } = new();
        public HashSet<string> Presented { get; } = new();
        public int Index { get; set; } = -1;

        /// <summary>分页游标（喜欢是毫秒时间戳、收藏是整数，都从响应里取）。</summary>
        public string Cursor { get; set; } = "0";

        /// <summary>还有没有下一页。</summary>
        public bool HasMore { get; set; } = true;

        /// <summary>清空（换搜索关键词时用）。</summary>
        public void Reset()
        {
            Items.Clear();
            Presented.Clear();
            Index = -1;
            Cursor = "0";
            HasMore = true;
        }
    }

    private readonly FeedContext _recommendFeed = new();
    private readonly FeedContext _followFeed = new();
    private readonly FeedContext _authorFeed = new();
    private readonly FeedContext _likesFeed = new();
    private readonly FeedContext _collectFeed = new();
    private FeedContext _feed = null!;

    // 用属性包一层，原有代码里的 _items / _index / _presented 全部不用改
    private List<Aweme> _items => _feed.Items;
    private int _index { get => _feed.Index; set => _feed.Index = value; }
    private HashSet<string> _presented => _feed.Presented;
    private int _refreshIndex = 2;

    /// <summary>
    /// 看过的作品 id，**跨「换一批」和重启都保留**（`data/watched.json`，上限 800）。
    ///
    /// 为什么不能只靠 <see cref="FeedContext.Presented"/>：按 R 换一批会清空它，
    /// 于是 presented_ids 变成空串，服务端按"新用户"给一批默认推荐——
    /// 和刚才看的几乎一样，用户看到的就是"刷新后全是重复"。
    /// 这份名单请求时取最近 150 个带给服务端。
    /// </summary>
    private readonly List<string> _watched = new();
    private readonly HashSet<string> _watchedSet = new(StringComparer.Ordinal);
    private bool _watchedDirty;

    private static string WatchedFile => Path.Combine(DouyinPaths.DataDirectory, "watched.json");

    private void LoadWatched()
    {
        try
        {
            if (!File.Exists(WatchedFile)) return;
            var list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(
                File.ReadAllText(WatchedFile));
            if (list is null) return;

            foreach (string id in list)
                if (!string.IsNullOrEmpty(id) && _watchedSet.Add(id)) _watched.Add(id);

            AppLog.Write($"[推荐] 载入 {_watched.Count} 个看过的 id");
        }
        catch (Exception ex)
        {
            AppLog.Write("载入看过列表失败：" + ex.Message);
        }
    }

    private void MarkWatched(Aweme a)
    {
        if (string.IsNullOrEmpty(a.Id) || !_watchedSet.Add(a.Id)) return;

        _watched.Add(a.Id);
        _watchedDirty = true;

        // 超过 800 就丢最旧的 200 个：URL 只带最近 150 个，
        // 再老的对去重没帮助，留着只会让文件变大
        if (_watched.Count <= 800) return;
        foreach (string old in _watched.Take(200)) _watchedSet.Remove(old);
        _watched.RemoveRange(0, 200);
    }

    private void SaveWatched()
    {
        if (!_watchedDirty) return;
        try
        {
            Directory.CreateDirectory(DouyinPaths.DataDirectory);
            File.WriteAllText(WatchedFile,
                System.Text.Json.JsonSerializer.Serialize(_watched));
            _watchedDirty = false;
        }
        catch (Exception ex)
        {
            AppLog.Write("保存看过列表失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 当前在哪个流。**互斥，用一个枚举管住**——以前是 _followMode / _authorMode
    /// 两个 bool，加"喜欢/收藏"就会变成四个 bool 互相打架（漏设一个就串流）。
    /// 下面几个属性是对外接口，现有赋值代码不用改。
    /// </summary>
    private enum FeedKind { Recommend, Follow, Author, Likes, Collect, Search }
    private FeedKind _kind = FeedKind.Recommend;

    /// <summary>当前是不是「关注」页（只刷关注的人）。</summary>
    private bool _followMode
    {
        get => _kind == FeedKind.Follow;
        set
        {
            if (value) _kind = FeedKind.Follow;
            else if (_kind == FeedKind.Follow) _kind = FeedKind.Recommend;
        }
    }

    /// <summary>当前是不是「喜欢」页（自己点过赞的）。</summary>
    private bool _likesMode
    {
        get => _kind == FeedKind.Likes;
        set
        {
            if (value) _kind = FeedKind.Likes;
            else if (_kind == FeedKind.Likes) _kind = FeedKind.Recommend;
        }
    }

    /// <summary>当前是不是「收藏」页。</summary>
    private bool _collectMode
    {
        get => _kind == FeedKind.Collect;
        set
        {
            if (value) _kind = FeedKind.Collect;
            else if (_kind == FeedKind.Collect) _kind = FeedKind.Recommend;
        }
    }

    /// <summary>当前是不是「搜索结果」页。</summary>
    private bool _searchMode
    {
        get => _kind == FeedKind.Search;
        set
        {
            if (value) _kind = FeedKind.Search;
            else if (_kind == FeedKind.Search) _kind = FeedKind.Recommend;
        }
    }

    private readonly FeedContext _searchFeed = new();
    private string _searchKeyword = "";
    /// <summary>下一页的 offset。-1 表示没有更多了。</summary>
    private int _searchOffset;

    // 图集：图片走单独的 HttpClient，缓存最近看过的几十张
    private readonly HttpClient _imageHttp = CreateImageHttp();
    private readonly Dictionary<string, byte[]> _imageCache = new();
    private bool _imageMode;
    private Aweme? _imageItem;
    private int _imageIndex;

    private MpvController? _mpv;
    private bool _mpvStarting;
    private bool _feedLoading;
    private bool _fullscreen;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private Rect _boundsBeforeFullscreen;
    /// <summary>自己维护的最大化状态（不用 WindowState.Maximized，见 ToggleMaximize）。</summary>
    private bool _maximized;
    private Rect _boundsBeforeMaximize;
    private bool _adjustingState;
    /// <summary>当前列表是不是某个作者的作品（此时不再自动补推荐流，否则会混在一起）。</summary>
    private bool _authorMode
    {
        get => _kind == FeedKind.Author;
        set
        {
            if (value) _kind = FeedKind.Author;
            else if (_kind == FeedKind.Author) _kind = FeedKind.Recommend;
        }
    }
    private bool _muted;
    /// <summary>启动时传给 mpv 的音量。目前没有音量 UI，固定 100（系统音量自己调）。</summary>
    private int _volume = 100;

    // ================= 弹幕 =================
    private int _danmakuSubId = -1;
    private DanmakuOverlay? _overlay;
    private string _danmakuAwemeId = "";
    private string? _danmakuAssPath;
    private long _danmakuLoadedTo;          // 已经拉到第几毫秒
    private bool _danmakuBusy;
    /// <summary>哪条作品的 file-loaded 已经到了。弹幕要等它，别跟视频抢带宽。</summary>
    private string _fileLoadedFor = "";

    // ================= 观看进度记忆 =================
    //
    // 切走再切回来，接着上次的位置播。**不是永久记住**：
    //   · 只记 5%–90% 之间的进度（开头没意义；结尾超出预取范围，恢复要重新拉）
    //   · 最多 50 条，超了丢最旧的
    //   · 10 分钟内有效，过期就从头播
    //   · 用过一次就删，避免"每次切回来都跳"
    private readonly Dictionary<string, (double Pos, DateTime At)> _positions = new();
    private const int MaxRememberedPositions = 50;
    private static readonly TimeSpan PositionTtl = TimeSpan.FromMinutes(10);

    /// <summary>file-loaded 之后要跳到的位置（秒）。0 表示不跳。</summary>
    private double _pendingSeek;

    /// <summary>当前这条的平台标签（video_tag）。只有详情接口给，异步补。</summary>
    private IReadOnlyList<string> _officialTags = Array.Empty<string>();

    /// <summary>当前列表里被标签规则筛掉了多少条（reset 时清零）。</summary>
    private int _filteredCount;
    private CancellationTokenSource? _danmakuCts;
    private readonly Dictionary<string, DanmakuItem> _danmakuItems = new();

    private readonly Stopwatch _switchTimer = new();
    private CancellationTokenSource? _prefetchCts;
    private int _consecutiveFailures;
    private bool _lastFromCache;
    private long _apiBitrate;

    public MainWindow()
    {
        InitializeComponent();
        _feed = _recommendFeed;
        CommentList.ItemsSource = _commentVms;
        LoadWatched();
        Closed += (_, _) =>
        {
            ReportPlayback();   // 关窗口时把最后这条的时长也报上去
            SaveWatched();
        };

        // 评论区的滚动条会被 ScrollViewer 的布局反复重置成系统宽度（实测 16.8px），
        // 设一次不够——2.5 秒后又被改回去。这里每次布局后纠正一遍。
        // 只在评论页生效，其他页面不碰。
        CommentScroll.LayoutUpdated += (_, _) =>
        {
            if (_sideTab == SideTab.Comments) SlimScrollBars(CommentScroll);
        };
        _client.Log += msg => Dispatcher.BeginInvoke(() => PushStatus(msg));
        // 强校验接口走「浏览器模板」：平时不碰浏览器，模板缺失/失效才抓一次
        _client.GetTemplate = ApiTemplate.Get;
        _client.CaptureTemplate = id => TemplateFetcher.CaptureAsync(id);
        _client.ClearTemplate = ApiTemplate.Clear;
        // secsdk 运行时头（x-tt-session-dtrait）：点赞这类写接口缺了会被静默丢弃
        _client.GetExtraHeaders = SecsdkHeaders.Get;
        _healthHandler = () => Dispatcher.BeginInvoke(UpdateExpiredBadge);
        LoginHealth.Changed += _healthHandler;
        Closed += (_, _) => LoginHealth.Changed -= _healthHandler;
        Surface.HandleCreated += OnSurfaceReady;

        // 进度条：250ms 刷一次就够了，太频繁反而白耗 CPU
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _progressTimer.Start();

        // 每 10 分钟从内置浏览器同步一次 Cookie。
        //
        // 为什么要做：我们保存的是登录那一刻的快照，而抖音会在浏览器里
        // 不断刷新登录凭据。不同步的话，快照慢慢失效，表现就是"登录老是掉"。
        // 只读 Cookie、不加载页面，1–2 秒，且只在空闲时做。
        _cookieSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _cookieSyncTimer.Tick += async (_, _) => await SyncCookiesQuietlyAsync();
        _cookieSyncTimer.Start();
    }

    private DispatcherTimer? _cookieSyncTimer;

    /// <summary>安静地同步一次浏览器 Cookie（不打扰用户、不弹窗、不阻塞操作）。</summary>
    private async Task SyncCookiesQuietlyAsync()
    {
        var session = _client.Session;
        if (session?.IsLoggedIn != true) return;
        if (JustSwitched) return;                    // 正在刷视频，别插一脚

        try
        {
            string? cookies = await WebCookieSync.ReadAsync();
            if (string.IsNullOrEmpty(cookies) || !cookies.Contains("sessionid=")) return;
            if (cookies == session.LoginCookies) return;

            session.LoginCookies = cookies;
            session.Save();
            AppLog.Write("已自动同步浏览器 Cookie（保持登录有效）");
        }
        catch (Exception ex)
        {
            AppLog.Write("自动同步 Cookie 失败：" + ex.Message);
        }
    }

    private DispatcherTimer? _progressTimer;
    private Action? _healthHandler;

    /// <summary>
    /// 右下角的登录提醒：过期和"设备漂移"都要显示，点一下直接去重新登录。
    /// 设备漂移更隐蔽——登录态还在、评论还能读，但推荐会变通用、点赞静默失败。
    /// </summary>
    private void UpdateExpiredBadge()
    {
        if (ExpiredBadge is null) return;

        var state = LoginHealth.Current;
        bool show = state is LoginHealth.State.Expired or LoginHealth.State.DeviceDrift;

        ExpiredBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show && ExpiredBadgeTitle is not null)
            ExpiredBadgeTitle.Text = state == LoginHealth.State.DeviceDrift
                ? "设备标识变了"
                : "登录已过期";
    }

    /// <summary>
    /// 登录态还在，但设备标识已经和登录时不一样了。
    ///
    /// 服务端把「账号 ↔ 设备」的绑定存在它自己那边，webid / ttwid / s_v_web_id
    /// 只要变一个，绑定就失效：评论还能读（所以健康检查会说"正常"），
    /// 但关注流会给填充内容、点赞静默失败、`profile/self` 直接说"未登录"。
    ///
    /// 2026-10-25 踩过一次：改了 webid 没重新登录，表现是"推荐变成大众视频"。
    /// 与其等用户自己发现，不如启动时主动查一遍。
    /// </summary>
    private void CheckDeviceDrift()
    {
        try
        {
            var session = DouyinSession.Load();
            if (session is null || !session.IsLoggedIn) return;

            string current = _client.Profile.BrowserWebId;
            if (current.Length == 0) return;

            if (session.LoginWebId.Length == 0)
            {
                // 老版本登录的会话没记过这个字段。把当前值当基准记下来，
                // 不用为了这个再让用户重新登录一次。
                session.LoginWebId = current;

                if (session.Save())
                    AppLog.Write($"[设备] 补记 webid 基准：{current}");
                else
                    AppLog.Write($"[设备] 补记基准失败（session.json 写不进去），下次启动会重试");

                return;
            }

            if (current == session.LoginWebId) return;

            AppLog.Write($"[设备] webid 变了：登录时 {session.LoginWebId}，现在 {current} —— 建议重新登录");
            LoginHealth.Set(LoginHealth.State.DeviceDrift);
        }
        catch (Exception ex)
        {
            AppLog.Write("设备漂移检查失败：" + ex.Message);
        }
    }

    private void OnExpiredBadgeClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _ = ReloginFreshAsync();
    }

    /// <summary>
    /// 判定过期后的重新登录：**先把内置浏览器的登录状态清掉**再弹扫码。
    ///
    /// 不清的话，登录窗口一打开页面就是"已登录"→ 窗口一闪就关 →
    /// 抓回来还是那份过期 Cookie，等于没重新登录（用户踩过两次）。
    /// </summary>
    private async Task ReloginFreshAsync()
    {
        // 先试着从浏览器同步：内置浏览器里可能还登录着，
        // 能同步成功就**不用扫码**（扫码很麻烦，能不扫就不扫）。
        _browserSyncTried = false;
        SetStatus("正在尝试用浏览器里的登录状态恢复…");

        if (await TryRefreshFromBrowserAsync())
        {
            string id = CurrentId;
            if (!string.IsNullOrEmpty(id))
            {
                var page = await _client.GetCommentsAsync(id, 0, 3);
                if (page.Comments.Count > 0)
                {
                    LoginHealth.Set(LoginHealth.State.Ok);
                    SetStatus("已用浏览器里的登录状态恢复，无需重新扫码");
                    return;
                }
            }
        }

        // 同步不回来才走扫码
        SetStatus("正在清理旧的登录状态…");
        ClearWebViewProfile();

        var session = _client.Session;
        if (session is not null)
        {
            session.LoginCookies = "";
            session.Uifid = "";
            session.Save();
        }

        _browserSyncTried = false;
        LoginHealth.Set(LoginHealth.State.Guest);
        await HandleLoginAsync();
    }
    /// <summary>按当前播放位置画底部进度条。时长优先取作品数据，拿不到就用 0（不画）。</summary>
    private void UpdateProgress()
    {
        if (ProgressFill is null || ProgressTrack is null) return;

        // 顺手同步登录过期徽章：不依赖事件，避免"状态改了但界面没反应"
        UpdateExpiredBadge();

        // 拖动期间由鼠标位置决定，别让定时器把条拽回去
        if (_progressDragging) return;

        double pos = _mpv?.Position ?? 0;
        double total = _mpv?.Duration ?? 0;

        if (total <= 0 || pos <= 0 || _imageMode)
        {
            ProgressFill.Width = 0;
            return;
        }

        double ratio = Math.Clamp(pos / total, 0, 1);
        double track = ProgressTrack.ActualWidth;
        ProgressFill.Width = track <= 0 ? 0 : track * ratio;
    }

    // ================= 进度条拖动 =================

    private bool _progressDragging;
    private DateTime _lastSeekAt = DateTime.MinValue;

    private void OnProgressMouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((_mpv?.Duration ?? 0) <= 0) return;      // 图集 / 还没加载出来

        _progressDragging = true;
        ProgressTrack.CaptureMouse();
        SeekToPointer(e, force: true);
        e.Handled = true;
    }

    private void OnProgressMouseMove(object sender, MouseEventArgs e)
    {
        if (!_progressDragging) return;
        SeekToPointer(e, force: false);
    }

    private void OnProgressMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_progressDragging) return;

        _progressDragging = false;
        ProgressTrack.ReleaseMouseCapture();

        // 松手时补一次精确 seek：拖动过程中的调用可能被节流掉
        SeekToPointer(e, force: true);
        e.Handled = true;
    }

    /// <summary>把进度条拖到鼠标位置并 seek。</summary>
    private void SeekToPointer(MouseEventArgs e, bool force)
    {
        double total = _mpv?.Duration ?? 0;
        double width = ProgressTrack.ActualWidth;
        if (total <= 0 || width <= 0) return;

        double ratio = Math.Clamp(e.GetPosition(ProgressTrack).X / width, 0, 1);

        // 先把条画到鼠标位置——seek 是异步的，不画会"拖了没反应"
        ProgressFill.Width = width * ratio;

        // 节流：鼠标移动事件每秒几十个，全发给 mpv 只会让它排队
        if (!force && (DateTime.Now - _lastSeekAt).TotalMilliseconds < 80) return;
        _lastSeekAt = DateTime.Now;

        double target = Math.Clamp(ratio * total, 0, Math.Max(0, total - 0.2));
        _ = _mpv!.SeekAsync(target);
    }

    // ================= 观看进度记忆 =================

    /// <summary>把当前这条的进度记下来（切走前调用）。</summary>
    private void RememberPosition()
    {
        if (_imageMode) return;
        if (_index < 0 || _index >= _items.Count) return;

        var cur = _items[_index];
        double pos = _mpv?.Position ?? 0;
        double dur = _mpv?.Duration ?? 0;

        // 时长拿不到、或者还没真正开始播，就没必要记
        if (dur <= 1 || pos <= 1) return;

        double ratio = pos / dur;

        // 开头 5% 内不记（等于从头看）；90% 之后也不记——
        // 那个位置已经超出"开头 1MB"的预取范围，恢复时还得重新拉，不如直接从头。
        if (ratio < 0.05 || ratio > 0.90)
        {
            _positions.Remove(cur.Id);
            return;
        }

        _positions[cur.Id] = (pos, DateTime.Now);

        if (_positions.Count > MaxRememberedPositions)
        {
            // 丢最旧的一条，避免长时间刷视频把内存撑起来
            string oldest = _positions.OrderBy(x => x.Value.At).First().Key;
            _positions.Remove(oldest);
        }
    }

    /// <summary>取出这条上次的进度（取出即删除，只恢复一次）。</summary>
    private double TakePosition(string id)
    {
        if (!_positions.TryGetValue(id, out var v)) return 0;

        _positions.Remove(id);
        if (DateTime.Now - v.At > PositionTtl) return 0;

        return v.Pos;
    }

    /// <summary>
    /// 彻底关掉主窗口的输入法。
    ///
    /// 只设 InputMethod.IsInputMethodEnabled 不够——那只管 WPF 的输入焦点，
    /// 系统 IME 仍然会在窗口激活时抢单键（按 F 弹出候选框，全屏就失效了）。
    /// ImmAssociateContext(hwnd, 0) 是直接断掉窗口和输入法上下文的关联。
    /// 主窗口没有任何文本输入，禁用没有任何副作用。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        // 返回值是原来的输入法上下文，搜索框要临时还回去（否则打不了中文）
        _imeContext = ImmAssociateContext(_hwnd, IntPtr.Zero);
    }

    private IntPtr _hwnd;
    private IntPtr _imeContext;

    private static void CollectVisual<T>(DependencyObject root, List<T> list) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) list.Add(t);
            CollectVisual(child, list);
        }
    }

    /// <summary>
    /// 把某个滚动区域里的滚动条换成细样式。
    ///
    /// **为什么必须在代码里做**：ScrollViewer 会给内部的 ScrollBar 设**局部** Width
    /// （实测 16.8px）。WPF 的优先级是「局部值 > 样式 Setter > 主题默认」，
    /// 所以 XAML 里改 Style、甚至换掉 ScrollViewer 的 ControlTemplate 都压不过它。
    /// 只能直接给 ScrollBar 赋 Style/Width——那才是局部值。
    /// </summary>
    private void SlimScrollBars(DependencyObject root)
    {
        var slim = TryFindResource(typeof(ScrollBar)) as Style;

        var bars = new List<ScrollBar>();
        CollectVisual(root, bars);

        foreach (var b in bars)
        {
            if (b.Style != slim) b.Style = slim;

            // ⚠️ 必须用 != 而不是 Math.Abs(...) > 0.1：
            // Width 默认是 NaN（Auto），NaN 参与的任何比较都是 false，
            // 用 Math.Abs 判断会导致"永远不设"——这里踩过一次。
            //
            // ⚠️ 还必须一起设 MinWidth/MinHeight：ActualWidth = max(MinWidth, Width)，
            // 只设 Width=3 而 MinWidth 还是系统给的 16.8 时，
            // 属性看着是 3、实际渲染还是 16.8（这个坑卡了很久）。
            if (b.Orientation == Orientation.Vertical)
            {
                if (b.Width != 3) b.Width = 3;
                if (b.MinWidth != 3) b.MinWidth = 3;
            }
            else
            {
                if (b.Height != 3) b.Height = 3;
                if (b.MinHeight != 3) b.MinHeight = 3;
            }
        }
    }

    /// <summary>
    /// 点画面暂停 / 继续。
    ///
    /// 视频画布那个 Win32 子窗口带 WS_EX_TRANSPARENT（收不到真实鼠标消息），
    /// 点击会落到 WPF 层，由 VideoHost 的 MouseLeftButtonUp 冒泡到这里。
    /// 图集模式下不处理——图集没有画面可暂停。
    /// </summary>
    private async void OnVideoAreaClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_imageMode || _mpv is null) return;

        await _mpv.TogglePauseAsync();

        // mpv 的 pause 是异步事件回来的，等一拍再读才准
        await Task.Delay(120);
        AppLog.Write($"点画面：暂停={_mpv.IsPaused}");
    }

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hImc);

    /// <summary>
    /// 每次窗口重新激活都断一次输入法。
    /// 点过视频区（HwndHost 是独立 Win32 窗口）之后，输入法上下文会重新挂到主窗口上，
    /// 结果按 G 弹出候选框、快捷键全部失效。
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        ImmAssociateContext(new System.Windows.Interop.WindowInteropHelper(this).Handle, IntPtr.Zero);
    }

    // ================= 启动 =================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureOnScreen();
        LayoutVideo();
        SetStatus("正在获取推荐…");

        InjectDemoImageIfRequested();
        RefreshShortcuts();
        CheckDeviceDrift();

        // 调试用：--author=<sec_uid> 直接打开某个作者的作品列表
        string? authorArg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--author=", StringComparison.Ordinal));
        if (authorArg is not null)
        {
            _ = LoadAuthorPostsAsync(authorArg["--author=".Length..], "指定作者");
            return;
        }

        // 调试用：--aweme=<id> 只播这一条（验证弹幕这类要看特定作品的场景）
        string? awemeArg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--aweme=", StringComparison.Ordinal));
        if (awemeArg is not null)
        {
            _ = LoadSingleAwemeAsync(awemeArg["--aweme=".Length..]);
            return;
        }

        // 先试着接着上次看：一次请求都不用，直接开播。
        // 恢复这条路再出问题也不能影响启动——兜底就是老老实实拉推荐。
        bool restored = false;
        try
        {
            restored = await TryRestoreLastSessionAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("恢复上次失败：" + ex.Message);
            LastSession.Clear();
        }
        if (restored) return;

        // 播放器和推荐流并行准备：谁先好都不等谁
        _ = LoadFeedAsync();
        await Task.CompletedTask;
    }

    /// <summary>
    /// 恢复上次退出时的现场：列表 + 位置 + 那条视频。
    ///
    /// 两个前提：
    ///   1. 保存时间在 48 小时内（再久推荐内容就太陈旧了）
    ///   2. 存下来的播放地址**还有效**——抖音的播放地址带鉴权参数，过几小时会失效。
    ///      这里用一个 1KB 的 Range 请求探一下，失效就老老实实重新拉推荐。
    ///
    /// 恢复成功后不主动拉新推荐：列表里还有几十条，够看一阵。
    /// 等翻到快见底时 EnsureBuffer 会自动补新的一批，不用额外逻辑。
    /// </summary>
    private async Task<bool> TryRestoreLastSessionAsync()
    {
        var snap = LastSession.Load();
        if (snap is null) return false;

        int idx = Math.Clamp(snap.Index, 0, snap.Items.Count - 1);
        var item = snap.Items[idx];

        _items.Clear();
        _presented.Clear();
        foreach (var a in snap.Items)
            if (_presented.Add(a.Id)) _items.Add(a);
        if (_items.Count == 0) return false;

        int saved = _items.FindIndex(x => x.Id == item.Id);
        if (saved < 0) saved = 0;

        // 索引存错的问题已经在 LastSession 里修掉了（原来是按整表长度夹，
        // 翻过 30 条后永远读成第 30 条），这里就老老实实接着上次那条播。
        int start = saved;

        var play = _items[start];
        string playUri = play.Video?.PlayAddr?.Uri ?? "";
        if (playUri.Length == 0) return false;

        // 播放地址带鉴权参数，放久了必然失效。存得太久就直接拉新推荐，
        // 免得先黑屏一次再重试。
        var age = DateTime.UtcNow - snap.SavedAt;
        if (age > TimeSpan.FromHours(6))
        {
            AppLog.Write($"上次现场已存 {age.TotalHours:0.#} 小时，地址多半失效，直接拉新推荐");
            LastSession.Clear();
            return false;
        }

        _index = start;
        _restoredSession = true;
        AppLog.Write($"接着上次：{_items.Count} 条，从第 {start + 1} 条开始（上次第 {saved + 1} 条，" +
                     $"存于 {age.TotalMinutes:0} 分钟前）");

        // 这里**不再先探活**：一次 1KB Range 要 450–590ms，等于每次启动都白等。
        // 地址真失效时 OnFileFailed 会刷新地址重试，整批失效就重新拉推荐。
        await PlayIndexAsync(_index, force: true);
        return true;
    }

    /// <summary>
    /// 调试入口：--aweme=&lt;id&gt; 只播这一条。
    /// 验证弹幕这类要看特定作品的场景时用，不然每次首条都是随机推荐。
    /// </summary>
    private async Task LoadSingleAwemeAsync(string awemeId)
    {
        SetStatus("正在取作品 " + awemeId + "…");
        var item = await _client.GetAwemeDetailAsync(awemeId);
        if (item is null)
        {
            SetStatus("取作品失败：" + awemeId);
            return;
        }

        _items.Clear();
        _presented.Clear();
        _items.Add(item);
        _index = 0;
        AppLog.Write($"单条调试：{awemeId} @{item.AuthorName}");
        await PlayIndexAsync(0, force: true);
    }

    /// <summary>
    /// 调试入口：--demo-image 会在列表最前面插一条本地图集。
    /// 推荐流（module/feed）实测只返回视频，扫 48 条 images 字段一条都没有，
    /// 所以图集 UI 只能靠注入数据验证。正常启动不会走这里。
    /// </summary>
    private void InjectDemoImageIfRequested()
    {
        if (!Environment.GetCommandLineArgs().Contains("--demo-image")) return;

        string? root = FindProjectRoot();
        if (root is null) { SetStatus("找不到项目根目录，无法加载演示图集"); return; }

        string dir = Path.Combine(root, "tmp", "demo");
        string Url(int i) => new Uri(Path.Combine(dir, $"img{i}.png")).AbsoluteUri;

        if (!File.Exists(Path.Combine(dir, "img1.png")))
        {
            SetStatus("演示图片不存在：" + dir);
            return;
        }

        _items.Insert(0, new Aweme
        {
            Id = "demo-image",
            Desc = "【图集测试】本地注入的假数据，用于验证图集显示与左右翻页",
            Author = new Author { Nickname = "图集测试" },
            Statistics = new Statistics { DiggCount = 1234, CommentCount = 56, ShareCount = 7 },
            Images = new List<ImageInfo>
            {
                new() { Width = 900, Height = 1200, UrlList = new() { Url(1) } },
                new() { Width = 900, Height = 1200, UrlList = new() { Url(2) } },
                new() { Width = 900, Height = 1200, UrlList = new() { Url(3) } },
            },
        });

        PushStatus("已注入演示图集");
    }

    /// <summary>窗口位置存到屏幕外时（换显示器/分辨率变化）拉回中间。</summary>
    private void EnsureOnScreen()
    {
        var wa = SystemParameters.WorkArea;
        bool offscreen = Left + Width < wa.Left + 120
                         || Left > wa.Right - 120
                         || Top + Height < wa.Top + 60
                         || Top > wa.Bottom - 60;

        if (!offscreen) return;

        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;
    }

    /// <summary>从 exe 往上找项目根（认解决方案文件，别认某个 md——文档会搬家）。</summary>
    private static string? FindProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DouyinDesktop.sln"))
                && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
        }
        return null;
    }

    private async void OnSurfaceReady(object? sender, IntPtr hwnd)
    {
        // 全屏切换等操作可能让 WPF 重建宿主窗口，句柄一换 mpv 就画到旧窗口上了，
        // 所以这里统一处理：旧实例销毁，新实例挂到新句柄。
        if (_mpv is not null)
        {
            var old = _mpv;
            _mpv = null;
            try { await old.DisposeAsync(); } catch { /* 已经在退出 */ }
        }
        await StartMpvAsync(hwnd);
    }

    private async Task StartMpvAsync(IntPtr hwnd)
    {
        if (_mpvStarting) return;
        _mpvStarting = true;
        try
        {
            string mpvPath = MpvLocator.Find();
            var mpv = await MpvController.StartAsync(new MpvOptions
            {
                MpvPath = mpvPath,
                ParentWindow = hwnd,
                Volume = _volume,
                Muted = _muted,
                LogPath = Path.Combine(AppLog.LogDirectory, $"mpv-{DateTime.Now:yyyyMMdd}.log"),
            });

            mpv.FileLoaded += OnFileLoaded;
            mpv.PlaybackEnded += OnPlaybackEnded;
            mpv.FileFailed += OnFileFailed;
            mpv.StatsChanged += s => Dispatcher.BeginInvoke(() => UpdateTechStats(s));
            mpv.PausedChanged += p => Dispatcher.BeginInvoke(() => SetStatus(p ? "已暂停" : "播放中"));
            mpv.TimePosChanged += OnTimePos;
            mpv.DurationChanged += OnDuration;
            mpv.BufferingChanged += b => Dispatcher.BeginInvoke(() =>
            {
                if (b) SetStatus("缓冲中…");
            });
            mpv.Crashed += msg => Dispatcher.BeginInvoke(() => SetStatus("播放器异常：" + msg));
            mpv.Log += msg => Dispatcher.BeginInvoke(() => PushStatus(msg));

            _mpv = mpv;
            SetStatus("播放器就绪");

            if (_index >= 0) await PlayIndexAsync(_index, force: true);
        }
        catch (Exception ex)
        {
            SetStatus("播放器启动失败：" + ex.Message);
        }
        finally
        {
            _mpvStarting = false;
        }
    }

    // ================= 推荐流 =================

    private async Task LoadFeedAsync(bool reset = false, int target = 10)
    {
        if (_feedLoading) return;
        _feedLoading = true;
        try
        {
            if (reset)
            {
                _items.Clear();
                _presented.Clear();
                _index = -1;
                _filteredCount = 0;
                // 游标也要一起回零，否则"重新加载"会从上次的位置继续
                _feed.Cursor = "0";
                _feed.HasMore = true;
            }

            SetStatus(_likesMode ? "正在读取你的喜欢…"
                    : _collectMode ? "正在读取收藏…"
                    : _followMode ? "正在读取关注…"
                    : "正在挑选视频…");
            IReadOnlyList<Aweme> got;
            long elapsed = 0;

            if (_searchMode)
            {
                if (_searchOffset < 0)
                {
                    SetStatus("没有更多搜索结果了");
                    return;
                }

                // 搜索接口对翻页频率极其敏感：第一页正常，第二页常常直接
                // 返回 verify_check（风控）。浏览器能翻是因为有真实滚动/点击行为。
                // 这里只能尽量放慢，拿不到就如实提示，不假装"没有更多"。
                if (_searchOffset > 0) await Task.Delay(4000);

                var page = await _client.SearchAsync(_searchKeyword, _searchOffset);
                if (!page.Success)
                {
                    SetStatus($"搜索「{_searchKeyword}」失败：{page.Message}");
                    return;
                }

                got = page.Items;
                _searchOffset = page.HasMore ? page.NextOffset : -1;

                // 同步给补货逻辑：它看的是 _feed.HasMore，
                // 不同步的话"没有更多"之后还会一直去请求
                _feed.HasMore = _searchOffset >= 0;
            }
            else if (_likesMode || _collectMode)
            {
                // 喜欢/收藏都是"我自己"的数据，游客态拿不到；
                // 服务端已判定失效时也别再发（profile/self 拿不到 sec_uid，结果只会是空列表）
                if (_client.Session?.IsLoggedIn != true || LoginHealth.Current == LoginHealth.State.Expired)
                {
                    string label = _likesMode ? "喜欢" : "收藏";
                    bool hadCookie = _client.Session?.IsLoggedIn == true;
                    _likesMode = false;
                    _collectMode = false;
                    _feed = _recommendFeed;
                    UpdateModeLabel();
                    SetStatus(hadCookie
                        ? "登录已失效：设置 → 账号 → 扫码重新登录"
                        : $"{label}需要先登录：设置 → 账号 → 扫码登录");
                    return;
                }

                string cursor = reset ? "0" : _feed.Cursor;
                PagedResult page;

                if (_likesMode)
                {
                    string secUid = await _client.GetSelfSecUidAsync();
                    if (secUid.Length == 0)
                    {
                        SetStatus("拿不到自己的账号信息，登录可能已失效（设置 → 账号 里能看到状态）");
                        return;
                    }
                    page = await _client.GetLikedAsync(secUid, cursor, _settings.FeedBatchSize);
                }
                else
                {
                    // 默认收藏夹（全部收藏）。
                    //
                    // 原来取 `collects/list` 的第一个夹子——那只是**自建夹子之一**，
                    // 不是用户要的"默认"。默认夹子走的是 `aweme/listcollection/`，
                    // 而且必须用 **POST**（GET 会回 404 Unsupported path(Janus)）。
                    page = await _client.GetAllCollectedAsync(cursor, _settings.FeedBatchSize);
                }

                if (!page.Success)
                {
                    SetStatus($"加载失败：{page.Message}");
                    return;
                }

                _feed.Cursor = page.NextCursor;
                _feed.HasMore = page.HasMore;
                elapsed = page.ElapsedMs;
                got = page.Items;
            }
            else if (_followMode)
            {
                // 关注流走 follow/feed，结构是 {cursor, data:[...]}，
                // 而且**必须登录**（游客态 data 是空的）。
                // 注意：凭据失效时这条接口有时仍会返回内容（宽松兜底），
                // 所以失效时也统一拦下，避免"关注页还有视频、喜欢/收藏却空了"的割裂感。
                if (_client.Session?.IsLoggedIn != true || LoginHealth.Current == LoginHealth.State.Expired)
                {
                    bool hadCookie = _client.Session?.IsLoggedIn == true;
                    // 状态要一起回退：只把 _followMode 置 false 的话，
                    // _feed 还指着关注流、标签还写着「关注」，后续切换会错乱。
                    _followMode = false;
                    _feed = _recommendFeed;
                    UpdateModeLabel();
                    SetStatus(hadCookie
                        ? "登录已失效：设置 → 账号 → 扫码重新登录"
                        : "关注页需要先登录：设置 → 账号 → 扫码登录");
                    return;
                }

                var r = await _client.GetFeedScrollAsync(_settings.FeedBatchSize, _refreshIndex++, "follow/feed");
                if (!r.Success)
                {
                    SetStatus("关注流加载失败：" + r.Message);
                    return;
                }

                // 关注流拿到空内容 = 服务端没把我们当登录用户（设备身份和 Cookie 对不上）。
                // 但快速连切时也会空（请求太密被挡），所以只在停下来之后才计入。
                if (r.Items.Count == 0)
                {
                    if (JustSwitched)
                    {
                        AppLog.Write("[关注流] 空内容（连切中，不计入）");
                    }
                    else
                    {
                        _followEmptyStreak++;
                        AppLog.Write($"[关注流] 空内容（连续 {_followEmptyStreak} 次）");
                        if (_followEmptyStreak >= 3)
                            LoginHealth.Set(LoginHealth.State.Expired);
                    }
                }
                else
                {
                    _followEmptyStreak = 0;
                }

                elapsed = r.ElapsedMs;

                // 关注流是**按发布时间倒序的作品流**，不是"每人一条"。
                // 短剧/漫剧号一天发几十条，一页 11 条里同一个作者能占 4 条，
                // 整页看起来就像"大众视频"（实测：11 条里只有 3–4 个不同作者）。
                // 按作者去重、只留最新一条，一页里能看到更多人。
                var seenAuthors = new HashSet<string>(StringComparer.Ordinal);
                got = r.Items
                    .Where(x => seenAuthors.Add(x.Author?.SecUid ?? x.Id))
                    .ToList();
            }
            // 「只看图集」的开关已经从设置里删掉了（推荐流实测 80 条 0 图集，
            // 开着只会连发 6 次请求然后报"没找到"）。
            //
            // ⚠️ 但**不能只是删 UI**：老配置里 ImageOnly 可能还是 true，
            // 那样界面上再也关不掉，用户会一直卡在"推荐流里没找到图集"。
            // 所以这里直接忽略这个字段，等于永久关闭。
            else
            {
                // 标签过滤会让一批剩不下几条，所以**循环拉到够 10 条**（最多 6 轮）。
                //
                // 关键：**每轮拉完立刻并入列表并开始播**，不等凑满 10 条——
                // 否则过滤很严时要干等 6 轮（十几秒）才出画面。
                // 拉的是 JSON（地址/标签/统计），**不下载视频**。
                // target：这一趟至少要凑多少条**新增**。首次加载 10 条，补货只要 3 条。
                const int MaxRounds = 6;

                // 标签过滤（2026-10-25 恢复）。
                //
                // 之前撤掉是因为设备标识被反复重置、推荐流内容与兴趣完全脱节，
                // 过滤会把整页筛空。设备问题修好后推荐恢复正常，过滤能命中。
                // 配套的"边拉边展示"保证筛得再狠也不会干等。
                var rule = CurrentTagRule;
                var seen = new HashSet<string>(_presented, StringComparer.Ordinal);
                int added = 0;
                int rounds = 0;
                int scanned = 0;
                bool started = false;

                // 过滤全空时要能说清"扫到了什么"，否则用户只会看到"没剩下内容"
                var tagHits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                // 把一批内容并进列表，返回新增条数。
                // 本地去重靠 _presented（当前流的），跨"换一批"/重启的去重靠 _watched（请求时带给服务端）。
                int Absorb(IReadOnlyList<Aweme> batch)
                {
                    var keptBatch = rule.IsEmpty ? batch : batch.Where(rule.Allows).ToList();
                    _filteredCount += batch.Count - keptBatch.Count;

                    int beforeCount = _items.Count;
                    foreach (var a in keptBatch)
                    {
                        MarkWatched(a);
                        if (!_presented.Add(a.Id)) continue;
                        _items.Add(a);
                        seen.Add(a.Id);
                    }
                    return _items.Count - beforeCount;
                }

                for (int round = 0; round < MaxRounds && added < target; round++)
                {
                    // 两个接口交替用。
                    //
                    // module/feed 支持 presented_ids，去重最准；
                    // tab/feed 是完全不同的池子——2026-12-08 实测：
                    // module/feed 58 条 vs tab/feed 24 条，**交集只有 1 条**。
                    // 只用 module/feed 时服务端推荐位有限，反复"换一批"容易拿到同一批，
                    // 表现就是"刷新后全是重复"。
                    FeedResult result;
                    switch (_settings.FeedSource)
                    {
                        case "module":
                            result = await _client.GetFeedAsync(_settings.FeedBatchSize, _watched);
                            break;

                        case "tab":
                            result = await _client.GetFeedScrollAsync(
                                _settings.FeedBatchSize, _refreshIndex++, "tab/feed");
                            break;

                        case "related":
                            // 以当前这条为种子。首屏还没播过任何视频时没有种子，
                            // 回退 module/feed（否则首屏永远是空的）。
                            result = _index >= 0 && _index < _items.Count
                                ? await _client.GetRelatedAsync(_items[_index].Id, _settings.FeedBatchSize)
                                : await _client.GetFeedAsync(_settings.FeedBatchSize, _watched);
                            break;

                        default:   // auto：两个接口交替
                            result = round % 2 == 1
                                ? await _client.GetFeedScrollAsync(
                                    _settings.FeedBatchSize, _refreshIndex++, "tab/feed")
                                : await _client.GetFeedAsync(_settings.FeedBatchSize, _watched);
                            break;
                    }
                    rounds++;

                    if (!result.Success)
                    {
                        if (added == 0) { SetStatus("获取失败：" + result.Message); return; }
                        break;
                    }

                    elapsed += result.ElapsedMs;

                    scanned += result.Items.Count;
                    foreach (var a in result.Items)
                        foreach (string t in a.Hashtags)
                            tagHits[t] = tagHits.GetValueOrDefault(t) + 1;

                    int gained = Absorb(result.Items);
                    added += gained;

                    // 第一轮只要有内容就先播上，后面的轮次在后台继续补。
                    //
                    // ⚠️ 必须带 `_index < 0`：只有"还没开始播"时才跳第一条。
                    // 漏了这个判断的话，翻到第 8 条时触发的补货（EnsureBuffer）
                    // 会把正在看的视频跳回列表第一个。
                    if (!started && _index < 0 && _items.Count > 0)
                    {
                        started = true;
                        await PlayIndexAsync(0);
                    }

                    // 这一轮一条都没新增 → 换 related 捞一批相关的。
                    // 以当前这条为种子，每次换种子就是新池子（实测 10 条 0 重复），
                    // 而且比推荐流更贴当前兴趣——看得下去的视频，它的相关推荐大概率也看得下去。
                    if (gained == 0 && _items.Count > 0)
                    {
                        int seedIdx = Math.Clamp(_index < 0 ? 0 : _index, 0, _items.Count - 1);
                        var rel = await _client.GetRelatedAsync(
                            _items[seedIdx].Id, _settings.FeedBatchSize);

                        if (rel.Success)
                        {
                            elapsed += rel.ElapsedMs;
                            scanned += rel.Items.Count;
                            added += Absorb(rel.Items);
                            AppLog.Write($"[推荐] module/tab 全重复，related 补 {rel.Items.Count} 条");
                        }
                    }

                    if (result.Items.Count == 0) break;   // 服务端没有更多了
                    if (rule.IsEmpty) break;              // 不过滤，一批就够
                }

                if (added == 0 && !rule.IsEmpty)
                {
                    // 说清楚扫了多少、流里都是什么标签 —— 用户才知道该填什么
                    string top = string.Join("、", tagHits
                        .OrderByDescending(x => x.Value)
                        .Take(6)
                        .Select(x => x.Key));

                    AppLog.Write($"[标签] 扫 {scanned} 条无命中，热门标签：{top}");
                    SetStatus(top.Length > 0
                        ? $"扫了 {scanned} 条没命中「{CurrentTagGroups.Describe(_settings.ActiveTagGroup)}」· 当前流热门：{top}"
                        : $"扫了 {scanned} 条，一条带标签的都没有 —— 先关掉过滤养几天推荐");
                    return;
                }

                PushStatus($"推荐流 +{added} 条 / {elapsed}ms（{rounds} 轮）");
                UpdateIndexLabel();
                return;      // 已经并入列表了，不用再走下面统一的处理
            }

            // 标签过滤**只对推荐流生效**。
            //
            // 喜欢/收藏/关注/搜索/作者主页是"我明确要看的东西"，
            // 按内容偏好筛掉等于凭空丢数据。
            // 用户报的"喜欢页随机缺几条"就是这个原因：
            // 默认分组屏蔽了 AI / 短剧 / 三角洲 / 王者荣耀 等标签，
            // 喜欢里凡是带这些标签的视频全被静默丢掉，看起来就像随机缺失。
            if (!_likesMode && !_collectMode) got = ApplyTagFilter(got);

            foreach (var a in got)
            {
                if (_presented.Add(a.Id)) _items.Add(a);
            }

            // 一批全被筛掉：得说清楚，否则用户会以为"加载不出来"是程序坏了
            var activeRule = CurrentTagRule;
            if (got.Count == 0 && !activeRule.IsEmpty)
            {
                PushStatus($"这一批 {elapsed}ms 全被标签规则筛掉了（{activeRule.Describe()}）");
                SetStatus("标签过滤太严，这批没剩下内容 —— 去 设置 → 播放 放宽规则");
                return;
            }

            // 技术数字只进日志；界面上说人话
            PushStatus($"{ModeLabel.Text} +{got.Count} 条 / {elapsed}ms");
            SetStatus($"{ModeLabel.Text} · 已加载 {_items.Count} 条（{elapsed / 1000.0:0.0} 秒）");

            if (_index < 0 && _items.Count > 0)
                await PlayIndexAsync(0);
            else
                UpdateIndexLabel();

            // 喜欢/收藏：补货之后封面墙也要跟着长，否则永远停在第 20 条
            if ((_likesMode || _collectMode) && ProfileList.ItemsSource is not null)
            {
                ProfileList.ItemsSource = null;
                ProfileList.ItemsSource = _items;
                ProfileCount.Text = $"{_items.Count} 条 · 点封面直接播";
                SyncProfileSelection();
            }
        }
        catch (Exception ex)
        {
            // 堆栈必须进日志——界面上只给一句人话，光看"Object reference..."没法排查
            AppLog.Write("加载失败：" + ex);
            SetStatus("这次没加载出来：" + ex.Message);
        }
        finally
        {
            _feedLoading = false;

            // 看过列表在这里落盘，而不是只在关闭窗口时存——
            // 任务管理器结束进程 / 强杀不会触发 Closed，那一批 id 就白记了。
            // 一次加载才写一次（约 20KB），不影响性能。
            SaveWatched();
        }
    }

    /// <summary>循环切到下一个标签分组，然后按新规则重新拉一批。</summary>
    private async Task SwitchTagGroupAsync()
    {
        var groups = CurrentTagGroups;
        if (groups.IsEmpty)
        {
            SetStatus("还没配标签分组（设置 → 播放 → 内容偏好）");
            return;
        }

        _settings.ActiveTagGroup = groups.Next(_settings.ActiveTagGroup);
        _settings.Save();

        SetStatus("标签组：" + groups.Describe(_settings.ActiveTagGroup));
        AppLog.Write($"[标签] 切到分组 {_settings.ActiveTagGroup}");

        // 规则变了，旧列表按旧规则筛的，不能再混着用
        _authorMode = false;
        _followMode = false;
        _feed = _recommendFeed;
        UpdateModeLabel();
        await LoadFeedAsync(reset: true);
    }

    /// <summary>当前生效的标签分组。</summary>
    private TagGroups CurrentTagGroups => TagGroups.Parse(_settings.TagGroupText);

    /// <summary>当前分组的过滤规则。</summary>
    private TagRule CurrentTagRule => TagRule.Parse(CurrentTagGroups.RulesOf(_settings.ActiveTagGroup));

    /// <summary>
    /// 画标签行：**只显示平台标签**（video_tag）。
    ///
    /// 平台标签比作者自己写的话题规整得多——是"美食 → 美食探店 → 餐厅探店"这种分级，
    /// 作者标签则五花八门（"抖音创作者大会""Reddit 有声小说"混在一起）。
    /// 没有平台标签就整行隐藏，不拿作者标签凑数。
    /// </summary>
    private void UpdateTagText(Aweme item)
    {
        if (TagText is null) return;

        var tags = _officialTags.Count > 0 ? _officialTags : item.OfficialTags;

        TagText.Text = string.Join("  ·  ", tags);
        TagText.Visibility = tags.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 异步拉一次详情，把平台标签补上。
    ///
    /// 推荐流不返回 video_tag（实测 30 条全 null），只有详情接口给。
    /// 不阻塞播放——拉到就刷新，拉不到就算了。
    /// </summary>
    private async Task FetchOfficialTagsAsync(Aweme item)
    {
        // 已经带了（比如从作者主页进来的作品）就不用再拉
        if (item.OfficialTags.Count > 0) return;

        try
        {
            var detail = await _client.GetAwemeDetailAsync(item.Id);

            // 拉的过程中用户可能已经切走了，别把别人的标签画上去
            if (detail is null || CurrentId != item.Id) return;

            _officialTags = detail.OfficialTags;
            UpdateTagText(item);
        }
        catch (Exception ex)
        {
            AppLog.Write("[标签] 拉详情失败：" + ex.Message);
        }
    }

    /// <summary>按当前分组的标签规则过滤。规则为空时原样返回。</summary>
    private IReadOnlyList<Aweme> ApplyTagFilter(IReadOnlyList<Aweme> items)
    {
        var rule = CurrentTagRule;
        if (rule.IsEmpty || items.Count == 0) return items;

        var kept = items.Where(rule.Allows).ToList();
        if (kept.Count < items.Count)
            AppLog.Write($"[标签] 过滤掉 {items.Count - kept.Count} 条（剩 {kept.Count}）");
        return kept;
    }

    private void UpdateMetaLine(Aweme item, string ip)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(ip)) parts.Add(ip);
        if (item.CreateTime > 0) parts.Add(item.CreatedLocal.ToString("yyyy-MM-dd HH:mm"));

        MetaLine.Text = string.Join(" · ", parts);
        MetaLine.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 切换信息流。目标流如果之前看过，直接恢复上次的位置和列表，
    /// 不重新拉数据——切来切去不该把推荐流刷没。
    /// </summary>
    private async Task SwitchFeedAsync(FeedContext target, string label)
    {
        _feed = target;
        UpdateModeLabel();

        if (target.Items.Count > 0)
        {
            int idx = Math.Clamp(target.Index, 0, target.Items.Count - 1);
            await PlayIndexAsync(idx, force: true);
            UpdateIndexLabel();
            SetStatus($"{label}：{target.Items.Count} 条（已恢复上次的位置）");
        }
        else
        {
            SetStatus($"正在加载{label}…");
            await LoadFeedAsync(reset: false);
        }
    }

    /// <summary>
    /// 执行搜索：切到搜索流并加载第一页。
    ///
    /// 搜索结果和推荐流是两套数据，所以用独立的 FeedContext——
    /// 搜完之后按 Esc / 点「推荐」能回到原来的推荐流，位置还在。
    /// </summary>
    private async Task StartSearchAsync(string keyword)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0) return;

        _searchKeyword = keyword;
        _searchOffset = 0;
        _searchFeed.Reset();

        _searchMode = true;
        await SwitchFeedAsync(_searchFeed, $"搜索「{keyword}」");

        // 和喜欢/收藏一样，结果用封面墙展示：搜出来的一屏能一眼扫完，
        // 比一条条划更适合"挑一个看"。
        if (_searchFeed.Items.Count > 0)
        {
            ShowMineWall($"搜索：{keyword}", _searchFeed.Items);
            SwitchTab(SideTab.Profile);
        }
    }

    /// <summary>
    /// 退出作者流：回推荐流 + 右侧切回「详情」页。
    /// U 和 Esc 共用——U 是开关，Esc 是"退一层"的直觉操作。
    /// 推荐流走缓存，不重新请求，位置还是离开时那一条。
    /// </summary>
    /// <summary>进入作者主页之前在哪一页（Esc 要回到这里，不是一律回推荐）。</summary>
    private FeedKind _kindBeforeProfile = FeedKind.Recommend;

    private async Task LeaveAuthorAsync()
    {
        // 回到进来的那一页：在关注页看某个作者的作品，Esc 应该回关注页。
        // 以前一律回推荐，刷关注流时点进作者主页再退出，位置就全丢了。
        var back = _kindBeforeProfile;
        _kind = back;

        switch (back)
        {
            case FeedKind.Follow:
                await SwitchFeedAsync(_followFeed, "关注");
                break;
            case FeedKind.Likes:
                await SwitchFeedAsync(_likesFeed, "喜欢");
                break;
            case FeedKind.Collect:
                await SwitchFeedAsync(_collectFeed, "收藏");
                break;
            case FeedKind.Search:
                await SwitchFeedAsync(_searchFeed, $"搜索「{_searchKeyword}」");
                break;
            default:
                await SwitchFeedAsync(_recommendFeed, "推荐");
                break;
        }

        SwitchTab(SideTab.Detail);
    }

    // ================= 喜欢 / 收藏 / 关注 =================

    private async void OnLikesClick(object sender, RoutedEventArgs e)
        => await EnterSideFeedAsync(FeedKind.Likes);

    private async void OnCollectClick(object sender, RoutedEventArgs e)
        => await EnterSideFeedAsync(FeedKind.Collect);

    private async void OnFollowClick(object sender, RoutedEventArgs e)
        => await EnterSideFeedAsync(FeedKind.Follow);

    private async void OnRecommendClick(object sender, RoutedEventArgs e)
    {
        if (_kind == FeedKind.Recommend) return;
        await LeaveAuthorAsync();
    }

    // ================= 搜索 =================

    private void OnSearchClick(object sender, RoutedEventArgs e) => OpenSearch();

    private void OpenSearch()
    {
        // 主窗口平时是断掉输入法的（不然 F / M 这些单键会被 IME 抢走）。
        // 搜索框要打中文，所以**临时把原来的输入法上下文还回去**，
        // 关掉浮层再断开。
        if (_hwnd != IntPtr.Zero && _imeContext != IntPtr.Zero)
            ImmAssociateContext(_hwnd, _imeContext);

        SearchPopup.IsOpen = true;
        SearchBox.Text = _searchKeyword;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseSearch()
    {
        // 关 Popup 会触发 OnSearchPopupClosed，那边统一收尾
        SearchPopup.IsOpen = false;
    }

    /// <summary>Popup 关闭（Esc / 回车 / 点外部都会走到这里）。</summary>
    private void OnSearchPopupClosed(object? sender, EventArgs e)
    {
        if (_hwnd != IntPtr.Zero)
            ImmAssociateContext(_hwnd, IntPtr.Zero);

        // 焦点还给窗口，否则快捷键全都收不到
        Focus();
    }

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            string keyword = SearchBox.Text.Trim();
            e.Handled = true;
            if (keyword.Length == 0) return;

            CloseSearch();
            await StartSearchAsync(keyword);
        }
    }

    /// <summary>
    /// 从标题栏切到「喜欢 / 收藏 / 关注」。
    /// 再点一次同一个 = 回推荐（和按 U 的直觉一致）。
    /// </summary>
    private async Task EnterSideFeedAsync(FeedKind kind)
    {
        if (_feedLoading) return;

        if (_kind == kind)
        {
            await LeaveAuthorAsync();
            return;
        }

        // 先判断登录：这三个都是"我"的数据，游客态没意义；
        // 服务端已经判定失效时同样拦下（三种入口行为一致）
        if (!EnsureLoginUsable()) return;

        _kind = kind;

        var (target, label) = kind switch
        {
            FeedKind.Likes => (_likesFeed, "喜欢"),
            FeedKind.Collect => (_collectFeed, "收藏"),
            _ => (_followFeed, "关注"),
        };

        AppLog.Write($"切到「{label}」");
        await SwitchFeedAsync(target, label);

        // 喜欢/收藏用「作者主页」那种封面墙展示：三列缩略图，点哪条播哪条，
        // 比一条条划更适合"翻自己的收藏"这种场景。
        if ((kind == FeedKind.Likes || kind == FeedKind.Collect) && _items.Count > 0)
        {
            ShowMineWall(label, _items);
            SwitchTab(SideTab.Profile);
        }
    }

    /// <summary>
    /// 把「我的喜欢 / 我的收藏」铺到封面墙上（和作者主页同一套界面）。
    /// </summary>
    private void ShowMineWall(string label, IReadOnlyList<Aweme> items)
    {
        // 清掉作者身份：这不是某个作者的作品，别和 _profileCache / _profileSecUid 混
        _profileSecUid = "";
        ProfileName.Text = label;
        ProfileAvatar.Source = null;

        // List 不是 ObservableCollection，同一个实例重新赋值才能触发刷新
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = items;

        ProfileCount.Text = $"{items.Count} 条 · 点封面直接播";
        SyncProfileSelection();
    }

    /// <summary>
    /// 封面墙滚到底自动补一页。
    ///
    /// 喜欢/收藏原来只在**第一次**进页面时拉一页（约 20 条），之后无论怎么翻都不再增长——
    /// 用户看到的就是"只有这些，缺了一大截"。实测喜欢列表能翻到 20 页 343 条，
    /// 所以这里按需补货：滚到距底部 240px 就拉下一页，翻到底再拉。
    /// </summary>
    private async void OnProfileListScroll(object sender, ScrollChangedEventArgs e)
    {
        // 只有喜欢/收藏走这套；作者主页是另一条分页路径（aweme/post），别混进来
        if (!_likesMode && !_collectMode) return;
        if (_feedLoading || !_feed.HasMore) return;
        if (e.ExtentHeight <= 0) return;

        // 没滚到底就别请求（ScrollChanged 触发得非常频繁）
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 240) return;

        AppLog.Write($"[封面墙] 滚到底，补一页（现有 {_items.Count} 条）");
        await LoadFeedAsync(reset: false);
    }

    // ================= 弹幕 =================

    /// <summary>
    /// 换作品时重置弹幕：摘掉上一条的字幕轨，重新开始拉。
    /// </summary>
    private void ResetDanmaku(Aweme item)
    {
        _danmakuCts?.Cancel();
        _danmakuCts?.Dispose();
        _danmakuCts = null;

        _danmakuItems.Clear();
        _danmakuLoadedTo = 0;
        _danmakuAwemeId = item.Id;
        _danmakuAssPath = null;

        // 详情页的弹幕数：接口只给分页、没有总数，所以显示"已加载到多少条"。
        // 没开弹幕功能时这里是"—"，避免让人以为这条视频真的一条弹幕都没有。
        if (DanmakuCountText is not null)
            DanmakuCountText.Text = _settings.Danmaku ? "0" : "—";

        int old = _danmakuSubId;
        _danmakuSubId = -1;
        if (old >= 0) _ = RemoveSubtitleQuietlyAsync(old);

        _overlay?.Clear();

        if (!_settings.Danmaku || item.IsImagePost) return;

        var cts = new CancellationTokenSource();
        _danmakuCts = cts;

        // 上一条的拉取任务可能还在收尾，它会把 _danmakuBusy 占着，
        // 新的这条就会直接 return —— 所以这里先清掉
        _danmakuBusy = false;
        _ = PumpDanmakuAsync(item, cts);
    }

    private async Task RemoveSubtitleQuietlyAsync(int id)
    {
        try { if (_mpv is not null) await _mpv.RemoveSubtitleAsync(id); }
        catch { /* 轨道可能已经跟着上一条视频没了 */ }
    }

    /// <summary>
    /// 一次拉一个 32 秒窗口，始终保持比播放位置超前 64 秒。
    /// 接口是分段返回的，只能边播边拉，不能一次要全部。
    /// </summary>
    private async Task PumpDanmakuAsync(Aweme item, CancellationTokenSource cts)
    {
        if (_danmakuBusy) return;
        _danmakuBusy = true;
        var ct = cts.Token;
        try
        {
            // 等**新视频真的起来了**再拉弹幕。
            //
            // 原来只看 time-pos > 0.05，但切换瞬间 time-pos 还是上一条的值，
            // 条件立刻成立 → 视频还在建连接，三个 32 秒窗口的弹幕请求就打出去了，
            // 直接抢走带宽（日志里 1.3 秒的加载延迟多半是这么来的）。
            int waited = 0;
            while (!ct.IsCancellationRequested && waited < 5000)
            {
                bool loaded = _fileLoadedFor == item.Id;
                if (loaded && (_mpv?.Position ?? 0) > 0.05) break;
                await Task.Delay(150, ct);
                waited += 150;
            }

            while (!ct.IsCancellationRequested)
            {
                double posSec = _mpv?.Position ?? 0;
                if (_danmakuLoadedTo >= (long)(posSec * 1000) + 64_000) break;

                long start = _danmakuLoadedTo;
                var page = await _client.GetDanmakuAsync(item.Id, start, start + 32_000, ct);
                if (ct.IsCancellationRequested) return;
                if (page.EndMs <= start) break;      // 服务端没给有效窗口，别死循环

                foreach (var d in page.Items) _danmakuItems[d.Id] = d;
                _danmakuLoadedTo = page.EndMs;

                if (_danmakuItems.Count > 0) await ApplyDanmakuAsync(item, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Write("弹幕失败：" + ex.Message); }
        finally
        {
            // 只有「还是当前这一轮」才解锁，避免旧任务把新任务的闸门打开
            if (ReferenceEquals(cts, _danmakuCts)) _danmakuBusy = false;
        }
    }

    /// <summary>把攒到的弹幕写到画面上：默认走浮层，也可以切回 mpv 字幕轨。</summary>
    private async Task ApplyDanmakuAsync(Aweme item, CancellationToken ct)
    {
        if (_mpv is null) return;

        // 详情页的弹幕数跟着走：每拉一段就更新，用户能看到"越攒越多"
        if (DanmakuCountText is not null)
            DanmakuCountText.Text = _danmakuItems.Count.ToString();

        var style = _settings.ToDanmakuStyle();

        if (_settings.DanmakuRenderer == "overlay")
        {
            if (_overlay is null)
            {
                _overlay = new DanmakuOverlay(this, VideoHost,
                    () => _mpv?.Position ?? 0,
                    () => _mpv?.IsPaused ?? false);
                _overlay.Show();
            }

            // 浮层接管后，字幕轨那条路要清干净，否则两套会叠在一起
            int old = _danmakuSubId;
            _danmakuSubId = -1;
            _danmakuAssPath = null;
            if (old >= 0) await RemoveSubtitleQuietlyAsync(old);

            _overlay.SetVideoSize(item.Video?.Width ?? 0, item.Video?.Height ?? 0);
            _overlay.SetStyle(style);
            _overlay.SetItems(_danmakuItems.Values);
            AppLog.Write($"弹幕浮层：{_danmakuItems.Count} 条 / 区域 {_settings.DanmakuArea}");
            return;
        }

        // 切回字幕轨时，之前开过的浮层要收掉，不然两套叠在一起
        _overlay?.Clear();

        string ass = DanmakuAss.Build(
            _danmakuItems.Values.ToList(),
            item.Video?.Width ?? 0, item.Video?.Height ?? 0,
            style);

        string dir = Path.Combine(DouyinPaths.DataDirectory, "danmaku");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, item.Id + ".ass");
        await File.WriteAllTextAsync(path, ass, ct);
        if (ct.IsCancellationRequested) return;

        if (_danmakuSubId < 0 || _danmakuAssPath != path)
        {
            int old = _danmakuSubId;
            if (old >= 0) await RemoveSubtitleQuietlyAsync(old);

            _danmakuSubId = await _mpv.AddSubtitleAsync(path);
            _danmakuAssPath = path;
            AppLog.Write($"弹幕挂上：{_danmakuItems.Count} 条，轨道 {_danmakuSubId}");
        }
        else
        {
            await _mpv.ReloadSubtitleAsync();
        }
    }

    /// <summary>
    /// 缓冲区快见底时补货。
    /// 留 6 条的余量而不是 3 条：拉一批要 2 秒多，余量太小的话
    /// 用户切到末尾时会干等，表现为"播到第 11 个又要重新加载"。
    /// </summary>
    private void EnsureBuffer()
    {
        // 作者主页模式下不补推荐流——混进来就不是"这个人的作品"了
        if (_feedLoading || _authorMode) return;
        // 喜欢/收藏是按游标翻页的，翻到底就别再请求了（否则会一直重复要最后一页）
        if ((_likesMode || _collectMode) && !_feed.HasMore) return;
        // 补货只要几条就够，别按"凑 10 条"来（那是首次加载的标准）
        if (_items.Count - _index <= 6)
            _ = LoadFeedAsync(target: 3);
    }

    /// <summary>
    /// 加载指定 sec_uid 的全部作品。
    /// 这是图集的唯一入口——推荐流几乎不推图文（实测 48 条里 0 条）。
    /// </summary>
    private async Task LoadAuthorPostsAsync(string secUid, string nickname)
    {
        if (string.IsNullOrEmpty(secUid))
        {
            SetStatus("拿不到作者信息");
            return;
        }

        SetStatus($"正在加载 @{nickname} 的作品…");
        var result = await _client.GetUserPostsAsync(secUid);
        if (!result.Success)
        {
            SetStatus("加载失败：" + result.Message);
            return;
        }

        // 记住"从哪一页进来的"：在关注页点作者主页，Esc 要回关注页，不是回推荐。
        if (_kind != FeedKind.Author) _kindBeforeProfile = _kind;

        _authorMode = true;
        _followMode = false;
        _feed = _authorFeed;
        _authorFeed.Items.Clear();
        _authorFeed.Presented.Clear();
        _authorFeed.Index = -1;
        _authorFeed.Items.AddRange(result.Items);

        int imageCount = result.Items.Count(x => x.IsImagePost);
        AppLog.Write($"作者作品：{result.Items.Count} 条，其中图集 {imageCount} 条");
        await PlayIndexAsync(0);
        SetStatus($"@{nickname} 的 {result.Items.Count} 条作品" +
                  (imageCount > 0 ? $"（含 {imageCount} 条图集）" : "") +
                  "，再按 U 回推荐");
    }

    // ================= 播放 =================

    /// <summary>当前这条的起播时间，切走时算 play_delta 上报给推荐系统。</summary>
    private DateTime _playStartedAt;
    private string _playReportId = "";

    /// <summary>
    /// 上报上一条的观看时长。
    ///
    /// 抖音推荐靠**观看时长**算兴趣权重：只点开不上报，服务端只知道"你看过"，
    /// 不知道你看了 3 秒还是 3 分钟，画像一直很浅，推荐就容易停在热门泛内容上。
    /// 失败静默，绝不阻塞切换。
    /// </summary>
    private void ReportPlayback()
    {
        if (_playReportId.Length == 0) return;

        long ms = (long)(DateTime.UtcNow - _playStartedAt).TotalMilliseconds;
        string id = _playReportId;
        _playReportId = "";

        // 不到 1.5 秒算"划过去了"，报了反而污染兴趣；超过 10 分钟按 10 分钟算
        if (ms < 1500) return;
        if (ms > 600_000) ms = 600_000;

        _ = Task.Run(async () =>
        {
            try { await _client.ReportPlayAsync(id, ms); }
            catch { /* 上报失败不影响任何东西 */ }
        });
    }

    private async Task PlayIndexAsync(int index, bool force = false)
    {
        if (index < 0 || index >= _items.Count) return;

        var item = _items[index];

        // 先把上一条的观看时长报上去，再开始新的
        ReportPlayback();

        // 真正播了才算"看过"。放这里而不是只在加载时记：
        // 启动恢复现场时不会走 LoadFeedAsync，只在加载处记会漏掉整段恢复的内容。
        MarkWatched(item);

        _playReportId = item.Id;
        _playStartedAt = DateTime.UtcNow;

        // 图集作品没有视频流，走图片展示
        if (item.IsImagePost)
        {
            _index = index;
            ResetDanmaku(item);              // 图集没有弹幕，顺手把上一条的字幕轨摘掉
            ShowInfo(item);
            await ShowImagePostAsync(item);
            UpdateIndexLabel();
            PrefetchAround(index);
            EnsureBuffer();
            SaveSessionIfNeeded();
            return;
        }

        if (!item.IsPlayable && !force)
        {
            // 不可播是常态（已删除 / 仅 App 可见 / 直播回放），
            // 界面上不用逐条喊，写日志就够了，免得刷屏吓人。
            PushStatus($"跳过不可播条目 {item.Id}");
            if (index < _items.Count - 1) { await PlayIndexAsync(index + 1); return; }
            SetStatus("这一段都是不可播的内容，换一条吧");
            return;
        }

        // 切走之前先把上一条的进度记下来（同一个 index 重播时不记，
        // 那种情况是"刷新地址重试"，进度本来就该保持）
        if (_index != index) RememberPosition();

        ExitImageMode();
        _index = index;

        // 这条以前看到一半就接着播。file-loaded 之后才真正 seek（见 OnFileLoaded）。
        _pendingSeek = TakePosition(item.Id);

        ShowInfo(item);

        if (_mpv is null)
        {
            SetStatus("播放器正在启动，稍等一下…");
            return;
        }

        if (string.IsNullOrEmpty(item.Video?.PlayAddr?.Uri))
        {
            SetStatus("这条拿不到播放地址（可能已删除，或只在手机端能看）");
            return;
        }

        _switchTimer.Restart();
        // 走本地代理：开头那段如果已经预取过，mpv 立刻就有数据可解
        string url = _proxy.UrlFor(item);

        try
        {
            await _mpv.LoadAsync(url);
        }
        catch (Exception ex)
        {
            // "loading failed" 基本都是播放地址过期了（列表里放了一会儿的老条目）。
            // 重新取一次详情换上新地址，再试一次——不行才报错。
            AppLog.Write($"加载失败（{ex.Message}），尝试刷新播放地址：{item.Id}");
            var fresh = await RefreshPlayUrlAsync(item);
            if (fresh is not null)
            {
                try
                {
                    await _mpv.LoadAsync(_proxy.UrlFor(fresh));
                    item = fresh;
                }
                catch (Exception ex2)
                {
                    SetStatus("加载失败：" + ex2.Message);
                }
            }
            else
            {
                SetStatus("加载失败：" + ex.Message);
            }
        }

        ResetDanmaku(item);
        _lastFromCache = _proxy.HasPrefetch(item.Id);
        PrefetchAround(index);
        UpdateIndexLabel();
        EnsureBuffer();
        SaveSessionIfNeeded();
    }

    /// <summary>已经为重试刷过地址的作品，避免同一个 id 无限重试。</summary>
    private readonly HashSet<string> _refreshTried = new();

    /// <summary>重新取一次详情换上新播放地址（老条目的地址会过期）。</summary>
    private async Task<Aweme?> RefreshPlayUrlAsync(Aweme item)
    {
        try
        {
            var fresh = await _client.GetAwemeDetailAsync(item.Id);
            if (fresh?.Video?.PlayAddr?.Uri is not { Length: > 0 }) return null;

            int at = _items.FindIndex(x => x.Id == item.Id);
            if (at >= 0) _items[at] = fresh;

            AppLog.Write($"播放地址已刷新：{item.Id}");
            return fresh;
        }
        catch (Exception ex)
        {
            AppLog.Write("刷新播放地址失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 切视频的节流：连按方向键时，上一条还没起播就跳下一条，
    /// 会出现"点了几下只前进一格"或者干脆加载失败。300ms 内只认一次。
    /// </summary>
    private DateTime _lastSwitchAt = DateTime.MinValue;

    private bool SwitchThrottled()
    {
        var now = DateTime.UtcNow;
        if (now - _lastSwitchAt < TimeSpan.FromMilliseconds(300)) return true;
        _lastSwitchAt = now;
        return false;
    }

    /// <summary>
    /// 用默认浏览器打开当前作品的网页版。
    ///
    /// 抖音收紧了接口签名后，评论、作者作品、点赞在客户端里都拿不到/发不出去，
    /// 这条路 0 开销、0 维护——需要评论或点赞时按 B 切过去看。
    /// </summary>
    private void OpenInBrowser()
    {
        if (_index < 0 || _index >= _items.Count)
        {
            SetStatus("还没有在播的作品");
            return;
        }

        string url = $"https://www.douyin.com/video/{_items[_index].Id}";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus("已在浏览器中打开");
        }
        catch (Exception ex)
        {
            SetStatus("打开浏览器失败：" + ex.Message);
        }
    }

    // ================= 点赞 =================

    /// <summary>本次运行里点过赞的作品（详情接口不保证每次都带 user_digged）。</summary>
    private readonly HashSet<string> _liked = new();
    private bool _likeBusy;

    private void OnLikeClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _ = ToggleLikeAsync();
    }

    private async Task ToggleLikeAsync()
    {
        if (_index < 0 || _index >= _items.Count) return;
        if (_likeBusy) return;

        var item = _items[_index];

        if (_client.Session?.IsLoggedIn != true)
        {
            SetStatus("点赞需要先登录（Ctrl+O → 账号）");
            return;
        }

        _likeBusy = true;
        try
        {
            bool like = !_liked.Contains(item.Id);
            if (!await _client.DiggAsync(item.Id, like))
            {
                SetStatus("点赞失败（可能是登录态失效）");
                return;
            }

            // status_code=0 不等于真的生效，所以尽量回读一次详情看 user_digged。
            // 但详情接口经常拿不到（风控）或者不带这个字段 —— 那就**不要下结论**，
            // 之前一律当成失败，导致明明点上了也显示"没有生效"。
            var check = await _client.GetAwemeDetailAsync(item.Id);
            int? actual = check?.UserDigged;

            if (actual is not null && (actual == 1) != like)
            {
                // 服务端返回 status_code=0 但状态没变：写接口被静默丢弃（缺 secsdk 头）。
                // 别骗用户说成功了，直接告诉他去哪点。
                SetStatus(like
                    ? "点赞没生效（接口被风控挡了）—— 按 B 在浏览器里点"
                    : "取消点赞没生效（同上）—— 按 B 在浏览器里操作");
                return;
            }

            if (like) _liked.Add(item.Id); else _liked.Remove(item.Id);
            UpdateLikeVisual(item);
            SetStatus(like ? "已点赞" : "已取消点赞");
        }
        finally { _likeBusy = false; }
    }

    private void UpdateLikeVisual(Aweme item)
    {
        bool liked = _liked.Contains(item.Id);
        long n = item.Statistics?.DiggCount ?? 0;

        // 服务端说已赞（user_digged==1）时，digg_count 里已经含了自己那一票；
        // 只有"本地刚点、服务端还没反映"时才 +1，否则数字会多算一个。
        if (liked && item.UserDigged != 1) n++;

        LikeText.Text = $"{(liked ? "♥" : "♡")} {Aweme.FormatCount(n)}";
        LikeText.Foreground = liked
            ? new SolidColorBrush(Color.FromRgb(0xFE, 0x2C, 0x55))
            : (Brush)FindResource("TextBrush");
    }

    /// <summary>
    /// 把当前现场存下来，下次启动接着看。
    /// 只记推荐流（关注/作者流是临时的，下次也没法原样恢复），
    /// 2 秒内只写一次——连按切换时不必每条都落盘。
    /// </summary>
    private void SaveSessionIfNeeded()
    {
        // 看过列表跟现场一起落盘：这里本来就有 2 秒节流，
        // 借它写一次，省得强杀进程时丢掉这一批 id（Closed 不会触发）。
        SaveWatched();

        // 只有推荐流值得恢复：关注/作者/喜欢/收藏都是临时的，下次也没法原样恢复
        if (_kind != FeedKind.Recommend) return;
        if (_index < 0 || _items.Count == 0) return;
        if ((DateTime.UtcNow - _lastSessionSave).TotalSeconds < 2) return;

        // 已经在写了就别排第二个（序列化 30 条要几毫秒，扔后台线程不挡切换）
        if (Interlocked.Exchange(ref _sessionSaving, 1) == 1) return;

        _lastSessionSave = DateTime.UtcNow;
        int idx = _index;
        var snapshot = _items.ToList();     // 快照：后台线程不能读正在变的列表

        _ = Task.Run(() =>
        {
            try { LastSession.Save(idx, snapshot); }
            finally { Interlocked.Exchange(ref _sessionSaving, 0); }
        });
    }

    // ================= 评论 =================

    private long _commentCursor;
    private bool _commentsLoading;
    private bool _commentsHasMore;
    private string _commentAwemeId = "";
    private readonly System.Collections.ObjectModel.ObservableCollection<CommentVm> _commentVms = new();

    private string CurrentId
        => _index >= 0 && _index < _items.Count ? _items[_index].Id : "";

    private enum SideTab { Detail, Comments, Profile }

    private SideTab _sideTab = SideTab.Detail;

    private readonly Dictionary<string, IReadOnlyList<Aweme>> _profileCache = new();
    private string _profileSecUid = "";
    private bool _profileSelecting;

    private void OnTabDetailClick(object sender, RoutedEventArgs e) => SwitchTab(SideTab.Detail);
    private void OnTabCommentsClick(object sender, RoutedEventArgs e) => SwitchTab(SideTab.Comments);
    private void OnTabProfileClick(object sender, RoutedEventArgs e) => SwitchTab(SideTab.Profile);

    private void SwitchTab(SideTab tab)
    {
        _sideTab = tab;

        TabDetail.Tag = tab == SideTab.Detail ? "active" : null;
        TabComments.Tag = tab == SideTab.Comments ? "active" : null;
        TabProfile.Tag = tab == SideTab.Profile ? "active" : null;

        DetailPane.Visibility = tab == SideTab.Detail ? Visibility.Visible : Visibility.Collapsed;
        CommentsPane.Visibility = tab == SideTab.Comments ? Visibility.Visible : Visibility.Collapsed;
        ProfilePane.Visibility = tab == SideTab.Profile ? Visibility.Visible : Visibility.Collapsed;

        if (tab == SideTab.Comments)
        {
            // 每次打开评论区都从顶部开始。
            // 不清的话会保留上次滚到的位置——在评论里翻到中间、切去详情再切回来，
            // 就停在中间，看起来像"打开时位置随机"。
            CommentScroll.ScrollToTop();
            _ = LoadCommentsAsync(reset: _commentAwemeId != CurrentId);

            // 滚动条样式：XAML 里的 Style/模板都压不过 ScrollViewer 内部给 ScrollBar
            // 设的局部 Width（实测 16.8px，改 Style 和 ControlTemplate 都没用），
            // 只能在代码里直接赋——局部赋值的优先级高于一切。
            SlimScrollBars(CommentScroll);
            // 模板可能还没应用（ScrollBar 尚未创建），布局完再补一次（幂等）
            Dispatcher.BeginInvoke(new Action(() => SlimScrollBars(CommentScroll)),
                                   DispatcherPriority.Loaded);
        }

        // 喜欢/收藏模式下，「主页」显示的是"我的喜欢/收藏"封面墙，
        // 不能再去拉当前作者的其它作品，否则刚填好的列表立刻被覆盖。
        if (tab == SideTab.Profile && !_likesMode && !_collectMode && !_searchMode) _ = LoadProfileAsync();
    }

    private async Task LoadCommentsAsync(bool reset)
    {
        string id = CurrentId;
        if (string.IsNullOrEmpty(id) || _commentsLoading) return;

        // 刚被限流过：直接告诉用户稍后再试，别继续撞接口
        if (reset && DateTime.Now < _commentCooldownUntil)
        {
            CommentEmpty.Text = "评论暂时取不到（请求太频繁），稍等一会儿再切回来";
            CommentEmpty.Visibility = Visibility.Visible;
            return;
        }

        if (reset || id != _commentAwemeId)
        {
            _commentAwemeId = id;
            _commentCursor = 0;
            _commentsHasMore = true;
            _commentVms.Clear();
            CommentEmpty.Visibility = Visibility.Collapsed;

            // 换了一条视频：列表清空后把滚动条也归零。
            // 内容变空时 WPF 一般会自动 clamp 到 0，但等新评论填进来时
            // 偏移量有时会被恢复成旧值，所以显式复位一次。
            CommentScroll.ScrollToTop();
        }
        if (!_commentsHasMore) return;

        _commentsLoading = true;
        try
        {
            var page = await _client.GetCommentsAsync(id, _commentCursor);

            // 加载期间用户可能已经切走了，别把上一条的评论塞进来
            if (id != CurrentId) return;

            foreach (var c in page.Comments) _commentVms.Add(new CommentVm(c));
            _commentCursor = page.Cursor;
            _commentsHasMore = page.HasMore;

            if (_commentVms.Count == 0)
            {
                // 空响应先按"限流"处理：冷却一段时间，别马上重试
                if (reset) _commentCooldownUntil = DateTime.Now.AddSeconds(90);
                CommentEmpty.Text = page.Total == 0 ? "暂无评论" : "评论暂时取不到（请求太频繁），稍后再试";
                CommentEmpty.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            SetStatus("评论加载失败：" + ex.Message);
        }
        finally
        {
            _commentsLoading = false;
        }
    }

    /// <summary>滚到接近底部就续一页。</summary>
    private void OnCommentScroll(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (e.ExtentHeight <= 0) return;
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 240) return;
        if (_commentsHasMore && !_commentsLoading) _ = LoadCommentsAsync(reset: false);
    }

    // ================= 作者主页 Tab =================

    /// <summary>
    /// 主页 Tab：作者的视频封面墙。只拉作品列表（含封面图 URL），不碰视频流。
    /// </summary>
    private async Task LoadProfileAsync()
    {
        if (_index < 0 || _index >= _items.Count) return;

        var author = _items[_index].Author;
        if (author is null || string.IsNullOrEmpty(author.SecUid))
        {
            ProfileName.Text = "拿不到作者信息";
            ProfileList.ItemsSource = null;
            return;
        }

        ProfileName.Text = "@" + author.Nickname;

        AppLog.Write($"[主页] 请求 {author.Nickname} / {author.SecUid}（当前已显示 {_profileSecUid}）");

        // 同一个作者不重复拉
        if (_profileSecUid == author.SecUid && ProfileList.ItemsSource is not null)
        {
            AppLog.Write("[主页] 同作者，跳过");
            return;
        }

        if (_profileCache.TryGetValue(author.SecUid, out var cached))
        {
            AppLog.Write($"[主页] 命中缓存 {cached.Count} 条");
            ShowProfile(author, cached);
            return;
        }

        // 换作者时先把上一位的作品清掉，否则加载期间会看到别人的视频
        ProfileList.ItemsSource = null;
        ProfileName.Text = "@" + author.Nickname;
        ProfileAvatar.Source = null;
        ProfileCount.Text = "加载中…";

        ProfileCount.Text = "加载中…";
        var result = await _client.GetUserPostsAsync(author.SecUid);
        if (!result.Success)
        {
            ProfileCount.Text = "";
            AppLog.Write("[主页] 失败：" + result.Message);
            SetStatus("主页加载失败：" + result.Message);
            return;
        }

        if (_profileCache.Count > 30) _profileCache.Clear();
        _profileCache[author.SecUid] = result.Items;
        ShowProfile(author, result.Items);
    }

    private void ShowProfile(Author author, IReadOnlyList<Aweme> posts)
    {
        _profileSecUid = author.SecUid ?? "";
        ProfileList.ItemsSource = posts;
        ProfileCount.Text = $"{posts.Count} 条作品 · 点封面直接播";

        // 把当前正在播的那条标出来
        SyncProfileSelection();

        if (author.AvatarThumb?.First is { Length: > 0 } avatar)
        {
            try { ProfileAvatar.Source = new BitmapImage(new Uri(avatar)); }
            catch (UriFormatException) { ProfileAvatar.Source = null; }
        }
        else
        {
            ProfileAvatar.Source = null;
        }
    }

    /// <summary>当前播放的这条在封面墙上高亮（程序设置选中，不触发播放）。</summary>
    private void SyncProfileSelection()
    {
        if (ProfileList.ItemsSource is not IReadOnlyList<Aweme> posts) return;

        _profileSelecting = true;
        ProfileList.SelectedItem = posts.FirstOrDefault(x => x.Id == CurrentId);
        _profileSelecting = false;
    }

    private async void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_profileSelecting) return;                     // 程序设的选中，不是用户点的
        if (ProfileList.SelectedItem is not Aweme item) return;
        if (ProfileList.ItemsSource is not IReadOnlyList<Aweme> posts) return;

        int idx = _items.IndexOf(item);

        // 主页列表和当前流不是一回事：先把这批作品灌进「作者主页」流。
        // **但喜欢/收藏模式下不能这么做**——那会把"我的喜欢"变成"某人的主页"，
        // 而且封面墙上点的本来就是当前流里的东西。
        if (idx < 0 && !_likesMode && !_collectMode)
        {
            if (_kind != FeedKind.Author) _kindBeforeProfile = _kind;

            _authorMode = true;
            _followMode = false;
            _feed = _authorFeed;
            _authorFeed.Items.Clear();
            _authorFeed.Presented.Clear();
            _authorFeed.Items.AddRange(posts);
            UpdateModeLabel();

            idx = _authorFeed.Items.IndexOf(item);
            if (idx < 0) return;
        }

        AppLog.Write($"主页点封面：{item.Id} -> 第 {idx + 1} 条");
        await PlayIndexAsync(idx, force: true);
    }

    /// <summary>右下角显示当前在哪个流。</summary>
    private void UpdateModeLabel()
    {
        string text = _authorMode ? "作者主页"
            : _likesMode ? "喜欢"
            : _collectMode ? "收藏"
            : _searchMode ? $"搜索：{_searchKeyword}"
            : _followMode ? "关注"
            : "推荐";
        ModeLabel.Text = text;

        // 非推荐流换个底色，一眼能看出来
        ModeBadge.Background = new System.Windows.Media.SolidColorBrush(
            _authorMode || _followMode || _likesMode || _collectMode || _searchMode
                ? System.Windows.Media.Color.FromRgb(0x3A, 0x1D, 0x26)
                : System.Windows.Media.Color.FromRgb(0x1F, 0x1F, 0x28));

        // 标题栏按钮跟着高亮，省得用户不知道自己在哪一页
        var accent = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xFE, 0x2C, 0x55));
        var normal = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x9A, 0x9A, 0xA6));
        if (NavRecommend is not null) NavRecommend.Foreground = _kind == FeedKind.Recommend ? accent : normal;
        if (NavLikes is not null) NavLikes.Foreground = _likesMode ? accent : normal;
        if (NavCollect is not null) NavCollect.Foreground = _collectMode ? accent : normal;
        if (NavFollow is not null) NavFollow.Foreground = _followMode ? accent : normal;
    }

    private void OnToggleReplies(object sender, RoutedEventArgs e)
    {
        AppLog.Write($"点击展开回复 sender={sender?.GetType().Name}");

        if (sender is not FrameworkElement { Tag: CommentVm vm })
        {
            AppLog.Write("  Tag 不是 CommentVm，绑定有问题");
            return;
        }

        if (vm.IsExpanded)
        {
            vm.Collapse();
            return;
        }

        _ = ExpandRepliesAsync(vm);
    }

    private async Task ExpandRepliesAsync(CommentVm vm)
    {
        string awemeId = CurrentId;
        if (string.IsNullOrEmpty(awemeId)) return;

        vm.SetLoading(true);
        try
        {
            var page = await _client.GetCommentRepliesAsync(awemeId, vm.Model.Id);
            if (page.Comments.Count == 0)
            {
                vm.SetLoading(false);
                SetStatus("没有更多回复");
                return;
            }
            vm.Expand(page.Comments);
        }
        catch (Exception ex)
        {
            vm.SetLoading(false);
            SetStatus("加载回复失败：" + ex.Message);
        }
    }

    // ================= 图集 =================

    private static HttpClient CreateImageHttp()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DeviceProfile.DefaultUserAgent);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
        return http;
    }

    private async Task ShowImagePostAsync(Aweme item)
    {
        _imageMode = true;
        _imageItem = item;
        _imageIndex = 0;

        AppLog.Write($"图集作品 {item.Id}：{item.Images?.Count ?? 0} 张");

        // HwndHost 永远盖在 WPF 内容之上，必须先把它藏起来，图片才看得见
        Surface.Visibility = Visibility.Collapsed;
        ImageLayer.Visibility = Visibility.Visible;

        if (_mpv is not null)
        {
            string audio = item.Music?.AudioUrl ?? "";
            if (audio.Length > 0)
            {
                // 图集没有视频流，但背景音乐照放
                try { await _mpv.LoadAudioAsync(audio); }
                catch (Exception ex) { PushStatus("音乐播放失败：" + ex.Message); }
            }
            else
            {
                try { await _mpv.StopAsync(); } catch { /* 已经停了 */ }
            }
        }

        await LoadImageAsync();
    }

    private async Task LoadImageAsync()
    {
        if (_imageItem?.Images is not { Count: > 0 } images) return;
        if (_imageIndex < 0 || _imageIndex >= images.Count) return;

        var info = images[_imageIndex];
        ImageIndexText.Text = $"{_imageIndex + 1} / {images.Count}";

        try
        {
            byte[] bytes = await GetImageBytesAsync(info);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            ImageView.Source = bmp;
        }
        catch (Exception ex)
        {
            SetStatus("图片加载失败：" + ex.Message);
        }

        // 每张显示 4 秒后自动翻下一张。放在这里而不是 EnterImageMode，
        // 是因为手动翻页（← →）也会走这条路——手动翻完要重新计时。
        RestartImageTimer();
    }

    // ================= 图集自动翻页 =================

    private DispatcherTimer? _imageTimer;

    /// <summary>图集自动翻页：一张 4 秒。最后一张停住（循环看同一组图没意义）。</summary>
    private void RestartImageTimer()
    {
        _imageTimer?.Stop();

        if (!_imageMode) return;
        if (_imageItem?.Images is not { Count: > 1 } images) return;
        if (_imageIndex >= images.Count - 1) return;      // 已经是最后一张

        _imageTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _imageTimer.Tick -= OnImageAutoTick;              // 防止重复订阅
        _imageTimer.Tick += OnImageAutoTick;
        _imageTimer.Start();
    }

    private async void OnImageAutoTick(object? sender, EventArgs e)
    {
        _imageTimer?.Stop();

        if (!_imageMode) return;
        if (_imageItem?.Images is not { Count: > 0 } images) return;
        if (_imageIndex >= images.Count - 1) return;

        // StepImageAsync 内部会 LoadImageAsync，那边再重启计时
        await StepImageAsync(1);
    }

    private async Task<byte[]> GetImageBytesAsync(ImageInfo info)
    {
        foreach (string url in info.UrlList ?? new List<string>())
        {
            if (string.IsNullOrEmpty(url)) continue;

            // 一个 CDN 地址不行就试下一个
            byte[]? bytes = await GetBytesAsync(url);
            if (bytes is not null) return bytes;
        }
        throw new InvalidOperationException("所有图片地址都不可用");
    }

    /// <summary>下载并缓存一张图（封面 / 图集 / 取色都走这里）。</summary>
    private async Task<byte[]?> GetBytesAsync(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (_imageCache.TryGetValue(url, out var cached)) return cached;

        try
        {
            byte[] bytes;

            // 调试用的本地图集（--demo-image）走文件读取，其余走 HTTP
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                string local = new Uri(url).LocalPath;
                if (!File.Exists(local)) return null;
                bytes = await File.ReadAllBytesAsync(local);
            }
            else
            {
                using var resp = await _imageHttp.GetAsync(url);
                if (!resp.IsSuccessStatusCode) return null;
                bytes = await resp.Content.ReadAsByteArrayAsync();
            }

            if (bytes.Length == 0) return null;

            if (_imageCache.Count > 60) _imageCache.Clear();
            _imageCache[url] = bytes;
            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    private async Task StepImageAsync(int delta)
    {
        if (!_imageMode || _imageItem?.Images is not { Count: > 0 } images) return;

        int next = Math.Clamp(_imageIndex + delta, 0, images.Count - 1);
        if (next == _imageIndex) return;
        _imageIndex = next;
        await LoadImageAsync();
    }

    private void ExitImageMode()
    {
        if (!_imageMode) return;
        _imageMode = false;
        _imageItem = null;
        _imageTimer?.Stop();
        ImageView.Source = null;
        ImageLayer.Visibility = Visibility.Collapsed;
        Surface.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 以当前视频为中心，预取前后各两条的开头一段。
    ///
    /// 顺序就是优先级：+1 最要紧（马上要切），然后 -1（回退），再 +2/-2。
    /// 每次切换取消上一轮——用户快速连按时，旧任务继续下只会挤占最新那条的带宽。
    /// 每条只取 1MB，不是整条下载（实测有的视频 207MB，全下既慢又浪费）。
    /// </summary>
    private void PrefetchAround(int index)
    {
        _prefetchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;

        // 进后台线程前先快照：_items 是普通 List，UI 线程随时可能 Add
        // （补货、加载下一页），后台边读边写会抛 InvalidOperationException。
        var snapshot = _items.ToList();

        _ = Task.Run(async () =>
        {
            // 先让当前这条把首包和缓冲建立起来，再开始预取。
            // 不延迟的话，切视频瞬间预取会和首包抢同一条连接，
            // 表现就是"当前这条反而要缓冲"——本末倒置。
            try { await Task.Delay(800, cts.Token); }
            catch (OperationCanceledException) { return; }

            // 顺序即优先级：用户主要往下刷，所以 +1 > +2 > +3 > -1。
            // 带宽不够时，先保证马上要切的那条完整，回退那条放到最后。
            //
            // 预取三条往下：只预取两条时，连续快速滑动很容易"每次都刚好错过"——
            // 上一轮还没下完就被 Cancel，结果一条都没预取成，表现就是一直缓冲。
            foreach (int offset in new[] { 1, 2, 3, -1 })
            {
                if (cts.IsCancellationRequested) return;

                int i = index + offset;
                if (i < 0 || i >= snapshot.Count) continue;

                var next = snapshot[i];
                if (!next.IsPlayable) continue;

                try { await _proxy.PrefetchAsync(next, cts.Token); }
                catch (OperationCanceledException) { return; }
                catch { /* 预取失败就等播放时透传 */ }
            }
        });
    }

    /// <summary>
    /// 切换节流用的时间戳。
    ///
    /// 播放失败时会「刷新地址重试 → 跳过下一条」，而 mpv 的 end-file 事件也是异步的，
    /// 两个来源叠在一起会把 NextAsync 连续触发好几次
    /// （日志里 1 秒内 loadfile 六七次 → 用户看到"视频疯狂跳、然后全变大众视频"）。
    /// 这里用时间戳限速，不用布尔锁——布尔锁一旦卡住就再也切不了。
    /// </summary>
    private DateTime _lastNextAt = DateTime.MinValue;

    private async Task NextAsync()
    {
        if (_items.Count == 0) return;

        // 用时间戳节流，**不要用布尔锁**：
        // 播放过程里可能有网络等待，一旦卡住布尔锁就永远释放不了，表现就是"切换不了"。
        DateTime now = DateTime.Now;
        if (now - _lastNextAt < TimeSpan.FromMilliseconds(250)) return;
        _lastNextAt = now;

        if (_index + 1 < _items.Count)
        {
            await PlayIndexAsync(_index + 1);
            return;
        }

        // 作者主页模式：翻完就是最后一条。
        // 这里**不能**走 LoadFeedAsync——那会往作者流里追加推荐内容，
        // 之后看到的就不是"这个人的作品"了（曾经出现过这种混流）。
        if (_authorMode)
        {
            SetStatus("已经是该作者的最后一条，按 Esc 回推荐");
            return;
        }

        // 已经到缓冲区末尾：等下一批
        SetStatus("正在加载更多…");
        await LoadFeedAsync();
    }


    private async Task PrevAsync()
    {
        if (_index > 0) await PlayIndexAsync(_index - 1);
        else SetStatus("已经是第一条");
    }

    private void OnFileLoaded()
    {
        long ms = _switchTimer.IsRunning ? _switchTimer.ElapsedMilliseconds : 0;
        _switchTimer.Stop();
        _consecutiveFailures = 0;
        _restoredSession = false;      // 恢复的那条播起来了，之后就不算"恢复中"了
        _fileLoadedFor = CurrentId;    // 弹幕从这一刻起才允许拉

        // 上次看到一半的那条，接着播。
        // 必须等 file-loaded：LoadAsync 返回时 mpv 还没建好解复用器，seek 会被丢掉。
        if (_pendingSeek > 0)
        {
            double target = _pendingSeek;
            _pendingSeek = 0;
            _ = _mpv?.SeekAsync(target);
        }

        string source = _lastFromCache ? "已预取" : "网络";
        Dispatcher.BeginInvoke(() =>
            SetStatus(ms > 0 ? $"已加载（{source}），耗时 {ms}ms" : "已加载"));
    }

    private void OnFileFailed(string reason)
    {
        // 图集放的是背景音乐，音乐挂了不该把整个作品跳过
        if (_imageMode)
        {
            Dispatcher.BeginInvoke(() => SetStatus("背景音乐加载失败"));
            return;
        }

        Dispatcher.BeginInvoke(async () =>
        {
            string id = _index >= 0 && _index < _items.Count ? _items[_index].Id : "?";

            // mpv 的加载失败是**异步**的 end-file，不是 LoadAsync 抛异常，
            // 所以刷新地址的重试必须挂在这里。每条只重试一次，避免死循环。
            if (_index >= 0 && _index < _items.Count && _refreshTried.Add(id))
            {
                AppLog.Write($"加载失败（{reason}），刷新地址重试：{id}");
                var fresh = await RefreshPlayUrlAsync(_items[_index]);
                if (fresh is not null)
                {
                    await PlayIndexAsync(_index, force: true);
                    return;
                }
            }

            _consecutiveFailures++;
            AppLog.Write($"加载失败 #{_consecutiveFailures} {id}: {reason}");
            SetStatus($"加载失败：{reason}");

            // 恢复出来的第一条就播不动：多半是整批地址都过期了，直接换一批新的
            if (_restoredSession)
            {
                _restoredSession = false;
                AppLog.Write("恢复的地址整批失效，重新拉推荐");
                SetStatus("上次的地址失效了，重新拉推荐…");
                await LoadFeedAsync(reset: true);
                return;
            }

            // 一条失败就跳过没问题；连续失败说明网络或凭据出了状况，继续跳只会刷完整个列表
            if (_consecutiveFailures >= 3)
            {
                SetStatus("连续 3 条加载失败。按 R 换一批，或检查网络。");
                return;
            }
            try { await NextAsync(); } catch (Exception ex) { SetStatus("切换失败：" + ex.Message); }
        });
    }

    private void OnPlaybackEnded()
    {
        Dispatcher.BeginInvoke(async () => await NextAsync());
    }

    private void OnTimePos(double pos)
    {
        Dispatcher.BeginInvoke(() =>
        {
            double dur = _mpv?.Duration ?? 0;
            Progress.Value = dur > 0 ? Math.Clamp(pos / dur, 0, 1) : 0;
            TimeText.Text = $"{Fmt(pos)} / {Fmt(dur)}";

            // 快播到已拉取的边缘了，接着往后拉一段（每 32 秒一次）
            if (_settings.Danmaku && !_danmakuBusy && _danmakuCts is { IsCancellationRequested: false } cts
                && _index >= 0 && _index < _items.Count
                && _items[_index].Id == _danmakuAwemeId
                && (long)(pos * 1000) + 32_000 > _danmakuLoadedTo)
            {
                _ = PumpDanmakuAsync(_items[_index], cts);
            }
        });
    }

    private void OnDuration(double dur)
    {
        Dispatcher.BeginInvoke(() => TimeText.Text = $"{Fmt(_mpv?.Position ?? 0)} / {Fmt(dur)}");
        _ = CheckLoginHealthAsync();
    }

    /// <summary>关注流连续空内容的次数（用来判断"登录态没被服务端认"）。</summary>
    private int _followEmptyStreak;

    /// <summary>
    /// 最近是否在快速切视频。
    ///
    /// ⚠️ 必须和 SwitchThrottled 用**同一个时间基准（UtcNow）**。
    /// 之前这里用 DateTime.Now（本地时间，比 UTC 快 8 小时），
    /// 和 UTC 时间戳相减得到负数 → 永远"刚切过" → 切换被永久拦死。
    /// </summary>
    private bool JustSwitched => (DateTime.UtcNow - _lastSwitchAt).TotalSeconds < 3;

    private DateTime _lastHealthCheck = DateTime.MinValue;
    private bool _browserSyncTried;

    /// <summary>
    /// 评论接口的冷却期。
    ///
    /// 抖音对评论请求限流很紧：连续几次就返回空 body（实测 14 秒内就被挡）。
    /// 空响应不能当成"登录过期"，也不该马上重试——越试挡得越久。
    /// </summary>
    private DateTime _commentCooldownUntil = DateTime.MinValue;

    /// <summary>
    /// 从内置浏览器同步一次登录凭据（浏览器那份会自己续期）。
    /// 每次运行最多试一次，避免反复起浏览器内核。
    /// </summary>
    private async Task<bool> TryRefreshFromBrowserAsync()
    {
        if (_browserSyncTried) return false;
        _browserSyncTried = true;

        var session = _client.Session;
        if (session is null) return false;

        SetStatus("正在从浏览器同步登录状态…");
        string? cookies = await WebCookieSync.ReadAsync();

        if (string.IsNullOrEmpty(cookies) || !cookies.Contains("sessionid="))
        {
            AppLog.Write("浏览器里没有可用的登录状态");
            SetStatus("浏览器里也没有登录状态，需要重新扫码");
            return false;
        }

        if (cookies == session.LoginCookies) return false;

        session.LoginCookies = cookies;
        session.Save();
        AppLog.Write("已从浏览器同步登录状态（" + SessionExpiry.Describe(cookies) + "）");
        return true;
    }

    /// <summary>
    /// 视频加载好后在后台拉一小页评论，用来判断登录态是否还有效。
    ///
    /// 抖音对过期登录态只返回空 body、不给错误码，所以"能不能读到评论"
    /// 是唯一可靠的判据。结果写到 LoginHealth，设置页和右下角读它显示。
    ///
    /// 什么时候会去起浏览器同步：只在这两种情况下 ——
    ///   1. 凭据快过期（不到 12 小时）
    ///   2. 评论读不到、判定已过期
    /// 平时启动**不会**碰浏览器。
    /// </summary>
    private async Task CheckLoginHealthAsync()
    {
        // 只在"还不知道状态"或"已经判定过期"时才查。
        // 状态正常就不查了——评论接口被频繁调用会被抖音短时限流，
        // 表现就是"刚登录能看，刷几条之后全空"，很容易被误判成登录过期。
        if (LoginHealth.Current == LoginHealth.State.Ok) return;
        if (JustSwitched) return;                            // 刚连切完，别下结论
        if (DateTime.Now < _commentCooldownUntil) return;   // 刚被限流过，别再撞

        // 正常状态 30 分钟才查一次；已经出现过一次空，就 20 秒后复查确认
        TimeSpan gap = _emptyStreak > 0 ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(30);
        if (DateTime.Now - _lastHealthCheck < gap) return;

        // Session 在第一次请求之前是 null（启动时"接着上次看"这条路不拉数据）。
        // 直接判 null 会把"还没加载"当成"没登录"，于是设置页出现
        // "已登录"和"登录状态：未登录"同时显示的怪状。
        DouyinSession session;
        try
        {
            session = _client.Session ?? await _client.EnsureSessionAsync();
        }
        catch
        {
            return;      // 网络问题判断不了，保持原状态
        }

        if (!session.IsLoggedIn)
        {
            LoginHealth.Set(LoginHealth.State.Guest);
            return;
        }

        string id = CurrentId;
        if (string.IsNullOrEmpty(id)) return;

        _lastHealthCheck = DateTime.Now;

        // 快过期就先同步，省得等它真的失效
        if (!_browserSyncTried
            && SessionExpiry.IsNearExpiry(session.LoginCookies, TimeSpan.FromHours(12)))
        {
            await TryRefreshFromBrowserAsync();
        }

        try
        {
            var page = await _client.GetCommentsAsync(id, 0, 5);

            if (page.Comments.Count > 0)
            {
                _emptyStreak = 0;
                AppLog.Write($"[登录检查] {id} 评论 {page.Comments.Count} 条 → 正常");
                LoginHealth.Set(LoginHealth.State.Ok);
                return;
            }

            // 零评论的视频也会返回空，所以不能一次就判定过期：
            // 连续两条都空才算（宁可晚一点提示，也别误报）。
            _emptyStreak++;
            AppLog.Write($"[登录检查] {id} 评论 0 条（连续 {_emptyStreak} 次）");

            if (_emptyStreak < 2)
            {
                if (LoginHealth.Current == LoginHealth.State.Unknown)
                    LoginHealth.Set(LoginHealth.State.Ok);
                return;
            }

            // 评论空 ≠ 登录失效：评论接口会被单独限流（日志里见过：
            // 同一时刻作者作品能拉 23 条、评论却是 0 条）。
            // 用"作者作品"交叉验证一下，能拉到就说明登录没问题。
            string? secUid = _index >= 0 && _index < _items.Count ? _items[_index].Author?.SecUid : null;
            if (!string.IsNullOrEmpty(secUid))
            {
                var posts = await _client.GetUserPostsAsync(secUid);
                if (posts.Success && posts.Items.Count > 0)
                {
                    AppLog.Write($"[登录检查] 作品能拉到 {posts.Items.Count} 条 → 登录正常，评论属于限流");
                    LoginHealth.Set(LoginHealth.State.Ok);
                    return;
                }
            }

            // 先亮提示，再去后台尝试救回来——不要等浏览器起完才让用户看到
            LoginHealth.Set(LoginHealth.State.Expired);
            AppLog.Write("[登录检查] 判定登录已过期");

            if (await TryRefreshFromBrowserAsync())
            {
                page = await _client.GetCommentsAsync(id, 0, 5);
                bool ok = page.Comments.Count > 0;
                AppLog.Write($"[登录检查] 同步后复查：{(ok ? "正常" : "仍然为空")}");
                if (ok)
                {
                    _emptyStreak = 0;
                    LoginHealth.Set(LoginHealth.State.Ok);
                }
            }
        }
        catch
        {
            // 网络问题不算登录失效，保持原状态
        }
    }

    /// <summary>连续读到空评论的次数（用于区分"零评论视频"和"登录失效"）。</summary>
    private int _emptyStreak;

    // ================= 界面 =================

    /// <summary>
    /// 底衬取画面主色调（不是模糊图——模糊图铺在两边看着很乱）。
    /// 视频的黑边由 mpv 自己画，所以颜色要同时设给 mpv 的 background-color；
    /// 图集的留白是 WPF 画的，设给 BackdropRect。
    /// </summary>
    private async Task UpdateBackdropAsync(Aweme item, ImageInfo? firstImage)
    {
        try
        {
            byte[]? bytes = firstImage is not null
                ? await GetImageBytesAsync(firstImage)
                : await GetBytesAsync(item.Video?.CoverUrl ?? "");

            if (bytes is null || bytes.Length == 0) return;

            var c = Darken(AverageColor(bytes), 0.34);
            BackdropRect.Fill = new SolidColorBrush(c);

            if (_mpv is not null && !item.IsImagePost)
                await _mpv.SetBackgroundColorAsync($"#{c.R:X2}{c.G:X2}{c.B:X2}");
        }
        catch
        {
            // 取色失败就保持深灰底，不影响播放
        }
    }

    /// <summary>缩到 8px 取平均色。够代表整体色调，又不会被局部亮块带偏。</summary>
    private static Color AverageColor(byte[] bytes)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(bytes);
        bmp.DecodePixelWidth = 8;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();

        var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight;
        if (w < 1 || h < 1) return Color.FromRgb(11, 11, 14);

        var px = new byte[w * h * 4];
        conv.CopyPixels(px, w * 4, 0);

        long r = 0, g = 0, b = 0;
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            b += px[i];
            g += px[i + 1];
            r += px[i + 2];
        }

        int n = Math.Max(1, w * h);
        return Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
    }

    private static Color Darken(Color c, double factor)
    {
        byte Ch(byte v) => (byte)Math.Clamp(v * factor, 0, 255);
        return Color.FromRgb(Ch(c.R), Ch(c.G), Ch(c.B));
    }

    // ================= 关注 / 取关 =================

    /// <summary>
    /// 关注/取关的结果覆盖（sec_uid → 是否已关注）。
    /// `Aweme.Author.FollowStatus` 是 init-only，而且只是"拉列表那一刻"的服务端快照，
    /// 操作完不能回头改模型，所以本地记一份覆盖值，之后的 ShowInfo 优先查它。
    /// </summary>
    private readonly Dictionary<string, bool> _followOverrides = new(StringComparer.Ordinal);

    private bool IsAuthorFollowed(Aweme item)
    {
        string secUid = item.Author?.SecUid ?? "";
        if (secUid.Length > 0 && _followOverrides.TryGetValue(secUid, out bool cached)) return cached;
        return item.Author?.FollowStatus == 1;
    }

    private void UpdateFollowVisual(Aweme item)
    {
        if (FollowRow is null || FollowBtn is null) return;

        string secUid = item.Author?.SecUid ?? "";
        if (secUid.Length == 0)
        {
            FollowRow.Visibility = Visibility.Collapsed;
            return;
        }

        bool followed = IsAuthorFollowed(item);
        FollowRow.Visibility = Visibility.Visible;
        FollowBtn.Content = followed ? "已关注" : "＋ 关注";
        FollowBtn.Background = followed
            ? new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x2C))
            : new SolidColorBrush(Color.FromRgb(0xFE, 0x2C, 0x55));
        FollowBtn.Foreground = followed
            ? new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x99))
            : Brushes.White;
        FollowBtn.ToolTip = (followed ? "点击取消关注（C）" : "点击关注这个作者（C）")
                           + " · 接口核对中，暂不发送请求";
    }

    // 注意：方法名不能叫 OnFollowClick —— 标题栏「关注」导航按钮已经用了这个名字。
    private void OnAuthorFollowClick(object sender, RoutedEventArgs e) => _ = ToggleFollowAsync();

    /// <summary>关注 / 取关当前视频的作者。</summary>
    private async Task ToggleFollowAsync()
    {
        if (_index < 0 || _index >= _items.Count) return;
        var item = _items[_index];
        string secUid = item.Author?.SecUid ?? "";
        string authorUid = item.Author?.Uid ?? "";
        if (secUid.Length == 0 || authorUid.Length == 0)
        {
            SetStatus("拿不到作者 uid，无法关注");
            return;
        }

        if (!EnsureLoginUsable()) return;

        // ⚠️ 2026-12-20：暂时不要再发请求。
        // 实测（当天日志）：登录成功后点「关注」，服务端回 HTTP 403，紧接着
        // 之后的请求就变成「用户未登录」——这个请求把账号登录态弄失效了。
        // 现按抓包改成了真实格式（body: type + 数字 user_id、带 dtrait 头），
        // 待用无效 user_id 实测确认不再 403 后再放开。
        const bool FollowApiReady = false;
        if (!FollowApiReady)
        {
            SetStatus("关注功能正在核对请求格式，暂不可用");
            return;
        }

        bool target = !IsAuthorFollowed(item);
        SetStatus(target ? $"正在关注 @{item.AuthorName}…" : $"正在取消关注 @{item.AuthorName}…");

        int code = await _client.FollowAsync(authorUid, target);
        if (code == 0)
        {
            _followOverrides[secUid] = target;
            UpdateFollowVisual(item);
            SetStatus(target ? $"已关注 @{item.AuthorName}" : $"已取消关注 @{item.AuthorName}");
        }
        else if (code == 8)
        {
            SetStatus("登录已失效，去 设置 → 账号 重新扫码登录");
        }
        else
        {
            SetStatus($"{(target ? "关注" : "取关")}失败（{code}）");
        }
    }

    /// <summary>
    /// 统一的"登录能不能用"检查。三个层级：
    ///   - 没有 Cookie           → 提示去登录
    ///   - 服务端已经判定失效（Expired）→ 别发注定失败的请求，直接提示重新扫码
    ///   - 正常                  → true
    ///
    /// 以前只在 `Session.IsLoggedIn`（Cookie 非空）就放行，于是登录态被服务端作废后：
    ///   · 关注流还能出内容（follow/feed 对失效凭据更宽松）
    ///   · 喜欢/收藏走 profile/self 拿 sec_uid，直接空
    /// 用户看到的就是"关注有，喜欢/收藏没有"。
    /// </summary>
    private bool EnsureLoginUsable()
    {
        if (_client.Session?.IsLoggedIn != true)
        {
            SetStatus("需要先登录：设置 → 账号 → 扫码登录");
            return false;
        }
        if (LoginHealth.Current == LoginHealth.State.Expired)
        {
            SetStatus("登录已失效：设置 → 账号 → 扫码重新登录");
            return false;
        }
        return true;
    }

    private void ShowInfo(Aweme item)
    {
        AuthorText.Text = "@" + item.AuthorName;
        UpdateFollowVisual(item);

        UpdateMetaLine(item, item.IpLabel);

        // Desc 也可能是 JSON null（服务端偶尔给），直接 .Length 会炸
        string desc = item.Desc ?? "";
        DescText.Text = string.IsNullOrWhiteSpace(desc) ? "（无文案）" : desc;

        // 标签：作者自己加的话题（列表里就有）+ 平台分类（只有详情接口给，异步补）
        _officialTags = item.OfficialTags;
        UpdateTagText(item);
        _ = FetchOfficialTagsAsync(item);

        // 固定高度里放不下就缩字号（14 → 13 → 12），配合滚动条
        DescText.FontSize = desc.Length switch
        {
            > 220 => 12,
            > 120 => 13,
            _ => 14,
        };
        DescText.LineHeight = DescText.FontSize + 9;
        DescScroll.ScrollToTop();

        var st = item.Statistics;
        // user_digged 是**服务端权威状态**（推荐流和详情都会带，实测 10/10 条有值）。
        // 给了就双向同步本地记忆——只加不删的话，在网页版取消过的赞这里会一直显示"已赞"。
        if (item.UserDigged is int digged)
        {
            if (digged == 1) _liked.Add(item.Id);
            else _liked.Remove(item.Id);
        }
        UpdateLikeVisual(item);
        CommentText.Text = $"💬 {Aweme.FormatCount(st?.CommentCount ?? 0)}";
        ShareText.Text = $"↗ {Aweme.FormatCount(st?.ShareCount ?? 0)}";

        MusicText.Text = item.Music is { Title.Length: > 0 }
            ? $"♪ {item.Music.Title} — {item.Music.Author}"
            : item.IsImagePost ? "♪ 无背景音乐" : "";

        ResetTechStats();

        // 底衬取画面主色调（视频的黑边交给 mpv 染色，图集的留白是 WPF 这块矩形）
        var firstImage = item.IsImagePost && item.Images is { Count: > 0 } ? item.Images[0] : null;
        _ = UpdateBackdropAsync(item, firstImage);
        LayoutVideo();

        if (item.IsImagePost && item.Images is { Count: > 0 } imgs0)
        {
            // 图集没有视频流：显示图片张数和尺寸，而不是 mpv 的分辨率/帧率
            VideoStatsPanel.Visibility = Visibility.Collapsed;
            ImageStatsPanel.Visibility = Visibility.Visible;
            ImageCountText.Text = $"{imgs0.Count} 张";
            ImageSizeText.Text = imgs0[0].Width > 0
                ? $"{imgs0[0].Width}×{imgs0[0].Height}"
                : "—";
        }
        else
        {
            VideoStatsPanel.Visibility = Visibility.Visible;
            ImageStatsPanel.Visibility = Visibility.Collapsed;
            _apiBitrate = item.Video?.MaxBitRate ?? 0;
            TechBitrate.Text = FormatBitrate(_apiBitrate);
        }

        // 评论 Tab 上不再挂数量（详情页的统计里有）
        _commentAwemeId = "";

        // 换视频后回到顶部，否则长文案还停在上一条的滚动位置
        DetailPane.ScrollToTop();

        // 画布尺寸固定铺满，不随作品宽高比变化——宽高比交给 mpv 做黑边
        UpdateIndexLabel();

        // 正在看评论/主页的话，切作品就跟着换。
        // **但喜欢/收藏模式例外**：那里的「主页」是"我的喜欢/收藏"封面墙，
        // 切下一条视频时只更新高亮，不能重新拉当前作者的主页（否则列表被换掉）。
        if (_sideTab == SideTab.Comments) _ = LoadCommentsAsync(reset: true);
        if (_sideTab == SideTab.Profile)
        {
            if (!_likesMode && !_collectMode && !_searchMode) _ = LoadProfileAsync();
            SyncProfileSelection();
        }
    }

    private void UpdateTechStats(VideoStats s)
    {
        // 图集没有视频流，mpv 可能还在报上一条视频的参数
        if (_imageMode) return;

        TechRes.Text = s.ResolutionText;
        TechFps.Text = s.FpsText;
        // mpv 对网络流常常不报 video-bitrate，用接口给的档位码率兜底
        TechBitrate.Text = s.BitrateBps > 0 ? s.BitrateText : FormatBitrate(_apiBitrate);
    }

    private void ResetTechStats()
        => TechRes.Text = TechFps.Text = TechBitrate.Text = "—";

    private static string FormatBitrate(long bps) => bps switch
    {
        >= 1_000_000 => $"{bps / 1_000_000.0:0.##} Mbps",
        > 0 => $"{bps / 1000.0:0} kbps",
        _ => "—",
    };

    private void UpdateIndexLabel()
    {
        if (IndexLabel is null) return;

        if (_index < 0 || _items.Count == 0)
        {
            IndexLabel.Text = "";
            return;
        }

        // 筛掉多少直接写在序号旁边 —— 用户能一眼看出过滤规则是不是太严
        IndexLabel.Text = _filteredCount > 0
            ? $"{_index + 1} / {_items.Count}（筛掉 {_filteredCount}）"
            : $"{_index + 1} / {_items.Count}";
    }

    /// <summary>
    /// 按当前视频的宽高比，把画布摆到 VideoHost 里（留黑边）。
    ///
    /// animate = true 时给宽高加个短缓动。切视频时用它——不同宽高比的作品
    /// 之间直接跳会"咯噔"一下，160ms 的缓动看起来就是滑过去的。
    /// 窗口拉伸时必须是 false，否则拖边框会拖泥带水。
    /// </summary>
    /// <summary>
    /// 画布**固定铺满**整个视频区，宽高比完全交给 mpv（--keepaspect=yes + --panscan=0）。
    ///
    /// 不要改回「按宽高比内接」：那样切换作品时尺寸会变（推荐流里横屏 16:9 和
    /// 竖屏 9:16 混着），无论先变还是后变，总有一边会露出上一条画面被挤压的样子。
    /// 现在尺寸永远不变，mpv 自己在新视频周围画边——边色由 background-color 决定
    /// （取画面主色调），所以不是死黑。
    /// </summary>
    private void LayoutVideo()
    {
        double w = VideoHost.ActualWidth, h = VideoHost.ActualHeight;
        if (w <= 1 || h <= 1) return;

        // 只在尺寸真的变了才赋值（拖动窗口时避免无谓的 SetWindowPos）
        if (Math.Abs(Surface.Width - w) < 0.5 && Math.Abs(Surface.Height - h) < 0.5) return;

        Surface.BeginAnimation(FrameworkElement.WidthProperty, null);
        Surface.BeginAnimation(FrameworkElement.HeightProperty, null);
        Surface.Width = w;
        Surface.Height = h;
    }

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => LayoutVideo();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => LayoutVideo();

    private void SetStatus(string msg)
    {
        StatusText.Text = msg;
    }

    /// <summary>技术日志写文件。界面上那行状态由 SetStatus 单独管，这里不再攒一份。</summary>
    private void PushStatus(string msg) => AppLog.Write(msg);

    // ================= 输入 =================

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            // 搜索框开着时，按键全部交给输入框（回车/Esc 由 OnSearchKeyDown 处理），
            // 否则输入 "f" 会触发全屏、输入 "s" 会跳下一条。
            if (SearchPopup.IsOpen) return;
            // Esc 是「退一层」，按这个顺序：
            //   全屏   -> 退全屏
            //   作者流 -> 回推荐（同时切回详情页）
            //   其它 Tab -> 回详情页
            if (e.Key == Key.Escape)
            {
                if (_fullscreen)
                {
                    ToggleFullscreen();
                    e.Handled = true;
                    return;
                }

                if (_authorMode || _searchMode)
                {
                    // 必须在 await 之前置 Handled：await 一让出，事件就已经返回了
                    e.Handled = true;
                    await LeaveAuthorAsync();
                    return;
                }

                if (_sideTab != SideTab.Detail)
                {
                    e.Handled = true;
                    SwitchTab(SideTab.Detail);
                }
                return;
            }

            // Ctrl+O 打开设置（不进快捷键表，避免和普通按键冲突）
            if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OnSettingsClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            string? action = _keyMap.ActionFor(e.Key);
            if (action is null) return;

            e.Handled = true;

            switch (action)
            {
                case "next":
                    if (SwitchThrottled()) break;
                    await NextAsync();
                    break;

                case "prev":
                    if (SwitchThrottled()) break;
                    await PrevAsync();
                    break;

                case "pause":
                    if (_mpv is not null) await _mpv.TogglePauseAsync();
                    break;

                case "seekBack":
                    if (_imageMode) { await StepImageAsync(-1); break; }
                    if (_mpv is not null)
                        await _mpv.SeekAsync(Math.Max(0, _mpv.Position - 5));
                    break;

                case "seekForward":
                    if (_imageMode) { await StepImageAsync(1); break; }
                    if (_mpv is not null)
                        await _mpv.SeekAsync(Math.Min(_mpv.Duration, _mpv.Position + 5));
                    break;

                case "mute":
                    await ToggleMuteAsync();
                    break;

                case "fullscreen":
                    ToggleFullscreen();
                    break;

                case "refresh":
                    // 喜欢/收藏页按 R = 重新拉第一页。
                    // 刚点过赞/收藏的新内容只有重新拉才会出现，
                    // 否则一直是进页面那天的快照——这也是"看起来少了一部分"的来源之一。
                    if (_likesMode || _collectMode)
                    {
                        string wallLabel = _likesMode ? "喜欢" : "收藏";
                        SetStatus($"刷新{wallLabel}…");
                        await LoadFeedAsync(reset: true);
                        if (_items.Count > 0) ShowMineWall(wallLabel, _items);
                        break;
                    }

                    _authorMode = false;
                    _followMode = false;
                    _feed = _recommendFeed;
                    UpdateModeLabel();
                    SetStatus("换一批…");
                    await LoadFeedAsync(reset: true);
                    break;

                case "author":
                    // U 是个开关：在作者流里回推荐，否则切到「主页」Tab。
                    //
                    // 喜欢/收藏模式下「主页」显示的是"我的喜欢/收藏"封面墙，
                    // 想看**当前这条的作者**作品，必须走这里显式切过去。
                    if (_authorMode)
                    {
                        await LeaveAuthorAsync();
                    }
                    else if (_likesMode || _collectMode)
                    {
                        var cur = _index >= 0 && _index < _items.Count ? _items[_index] : null;
                        if (cur?.Author?.SecUid is { Length: > 0 } su)
                        {
                            _likesMode = false;
                            _collectMode = false;
                            await LoadAuthorPostsAsync(su, cur.AuthorName);
                            SwitchTab(SideTab.Profile);
                        }
                        else
                        {
                            SetStatus("拿不到这条的作者信息");
                        }
                    }
                    else
                    {
                        SwitchTab(SideTab.Profile);
                    }
                    break;

                case "taggroup":
                await SwitchTagGroupAsync();
                break;

            case "follow":
                    _followMode = !_followMode;
                    _authorMode = false;
                    await SwitchFeedAsync(
                        _followMode ? _followFeed : _recommendFeed,
                        _followMode ? "关注" : "推荐");
                    break;

                case "search":
                    OpenSearch();
                    break;

                case "tab":
                    SwitchTab(_sideTab switch
                    {
                        SideTab.Detail => SideTab.Comments,
                        SideTab.Comments => SideTab.Profile,
                        _ => SideTab.Detail,
                    });
                    break;

                case "openweb":
                    OpenInBrowser();
                    break;

                case "like":
                    await ToggleLikeAsync();
                    break;

                case "followAuthor":
                    await ToggleFollowAsync();
                    break;

                case "login":
                    await HandleLoginAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            SetStatus("操作失败：" + ex.Message);
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 滚轮一格一格地滚会连续触发，节流和键盘共用同一个时间窗，
        // 否则滚一下能跳好几条，上一条还没起播就被顶掉了。
        if (SwitchThrottled())
        {
            e.Handled = true;
            return;
        }

        if (e.Delta < 0) _ = NextAsync();
        else if (e.Delta > 0) _ = PrevAsync();
        e.Handled = true;
    }

    private async Task ToggleMuteAsync()
    {
        if (_mpv is null) return;
        _muted = !_muted;
        await _mpv.SetMuteAsync(_muted);
        SetStatus(_muted ? "已静音" : "已取消静音");
    }

    private void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;

        // 只动可见性和窗口位置，不动 WindowStyle —— 改样式会让 WPF 重建窗口句柄，
        // mpv 就画到旧句柄上去了，只能重启播放器（表现为黑屏重新缓冲）
        TitleBar.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        SidePanel.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;

        if (_fullscreen)
        {
            _stateBeforeFullscreen = WindowState;
            _boundsBeforeFullscreen = new Rect(Left, Top, Width, Height);

            // WindowState=Maximized 只会铺到工作区，任务栏还露着。
            // 无边框窗口直接铺到整块屏幕，才是真的全屏。
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            ApplyFullscreenBounds();
            Topmost = true;
        }
        else
        {
            Topmost = false;
            Left = _boundsBeforeFullscreen.Left;
            Top = _boundsBeforeFullscreen.Top;
            Width = _boundsBeforeFullscreen.Width;
            Height = _boundsBeforeFullscreen.Height;
            WindowState = _stateBeforeFullscreen;
        }

        LayoutVideo();
    }

    private const uint MonitorDefaultToNearest = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorRect
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public MonitorRect rcMonitor;
        public MonitorRect rcWork;
        public uint dwFlags;
    }

    /// <summary>
    /// 铺满**当前窗口所在那块屏幕**，而不是主屏。
    ///
    /// 原来固定用 SystemParameters.PrimaryScreen*：窗口拖到第二块屏幕后按 F，
    /// 画面会跳回主屏铺满，副屏上留一块空窗口。
    /// </summary>
    private void ApplyFullscreenBounds()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        IntPtr mon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var mi = new MonitorInfo { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };

        if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
        {
            // rcMonitor 是物理像素，WPF 的 Left/Top/Width/Height 是 DIP，按当前 DPI 换算
            var src = PresentationSource.FromVisual(this);
            double sx = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

            double w = (mi.rcMonitor.Right - mi.rcMonitor.Left) * sx;
            double h = (mi.rcMonitor.Bottom - mi.rcMonitor.Top) * sy;
            if (w > 1 && h > 1)
            {
                Left = mi.rcMonitor.Left * sx;
                Top = mi.rcMonitor.Top * sy;
                Width = w;
                Height = h;
                return;
            }
        }

        // 拿不到显示器信息就退回主屏（保持老行为，至少能全屏）
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
    }

    // ================= 标题栏按钮 =================

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        if (_fullscreen) { ToggleFullscreen(); return; }
        ToggleMaximize();
    }

    /// <summary>
    /// 自己实现最大化：不用 WindowState.Maximized。
    ///
    /// 因为 WindowChrome 的 Maximized 是按**屏幕**尺寸算的（2560×1440），
    /// 不是工作区（2560×1400），底部 48px 会盖在任务栏下面，
    /// 而且 MaxHeight 对它无效。直接设 Left/Top/Width/Height 到工作区最省事。
    /// </summary>
    private void ToggleMaximize()
    {
        if (!_maximized)
        {
            _boundsBeforeMaximize = new Rect(Left, Top, Width, Height);
            _maximized = true;

            var wa = SystemParameters.WorkArea;
            Left = wa.Left;
            Top = wa.Top;
            Width = wa.Width;
            Height = wa.Height;
        }
        else
        {
            _maximized = false;
            Left = _boundsBeforeMaximize.Left;
            Top = _boundsBeforeMaximize.Top;
            Width = _boundsBeforeMaximize.Width;
            Height = _boundsBeforeMaximize.Height;
        }

        UpdateMaxIcon();
        LayoutVideo();
    }

    private void UpdateMaxIcon()
    {
        MaxIcon.Data = System.Windows.Media.Geometry.Parse(_maximized
            ? "M2.5,0.5 L9.5,0.5 L9.5,7.5 M0.5,2.5 L7.5,2.5 L7.5,9.5"
            : "M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_keyMap, _settings, _client, HandleLoginAsync, HandleLogout)
        {
            Owner = this,
        };
        win.ShowDialog();

        // 设置里可能改了/取消了快捷键，回来要刷新详情页那张表
        RefreshShortcuts();

        // 弹幕开关可能变了：关掉就摘轨道，开着且已有数据就只重排样式（不重新请求）
        if (_index >= 0 && _index < _items.Count)
        {
            var item = _items[_index];
            if (!_settings.Danmaku || item.IsImagePost) ResetDanmaku(item);
            else if (_danmakuItems.Count > 0) _ = ApplyDanmakuAsync(item, CancellationToken.None);
            else ResetDanmaku(item);
        }
    }

    /// <summary>
    /// 详情页的快捷键提示：只显示当前真正有绑定的，取消掉的自动隐藏。
    /// </summary>
    private void RefreshShortcuts()
    {
        var rows = KeyMap.Actions
            .Where(def => !def.Basic)              // 上下左右这些基础键不列
            .Select(def => new { def, key = _keyMap.Get(def.Id) })
            .Where(x => x.key != Key.None)         // 取消掉的不列
            .Select(x => new { Key = KeyMap.KeyText(x.key), Action = x.def.Label })
            .ToList();

        ShortcutList.ItemsSource = rows;
        ApplyShortcutVisibility();
    }

    private void OnToggleShortcuts(object sender, RoutedEventArgs e)
    {
        _settings.ShowShortcuts = !_settings.ShowShortcuts;
        _settings.Save();
        ApplyShortcutVisibility();
    }

    private void ApplyShortcutVisibility()
    {
        ShortcutList.Visibility = _settings.ShowShortcuts
            ? Visibility.Visible : Visibility.Collapsed;
        ShortcutToggle.Text = _settings.ShowShortcuts ? "快捷键 ▾" : "快捷键 ▸";
    }

    /// <summary>扫码登录。返回是否真的登上了（取消或失败返回 false）。</summary>
    private async Task<bool> HandleLoginAsync()
    {
        // 只要当前**已经有登录态**（不管健康检查说它是正常还是过期），
        // 点「重新登录」就必须先把浏览器里的旧登录清掉再弹窗。
        //
        // 以前只在 Expired 时清：已登录状态点「重新登录」，登录窗口一打开
        // 页面就是"已登录"，窗口一闪就关，抓回来还是原来那份 Cookie
        // —— 等于什么都没做，用户会以为"重新登录了但没变化"。
        var previous = _client.Session;
        bool relogin = previous?.IsLoggedIn == true;

        if (relogin)
        {
            // **不要删浏览器目录**！那样 localStorage(webid) 和 ttwid 全丢，
            // 每次重新登录都换一套设备标识，服务端要重新绑定，推荐会先准后泛。
            // 只清登录 Cookie，交给 LoginWindow 在页面加载前做。
            previous!.LoginCookies = "";
            previous.Uifid = "";
            previous.Save();

            _browserSyncTried = false;
            _emptyStreak = 0;
            LoginHealth.Set(LoginHealth.State.Guest);
        }

        var win = new LoginWindow(freshLogin: relogin) { Owner = this };
        win.ShowDialog();

        if (string.IsNullOrEmpty(win.Cookies))
        {
            SetStatus("已取消登录");
            return false;
        }

        var session = await _client.EnsureSessionAsync();
        session.LoginCookies = win.Cookies;

        // 关键：把设备标识**对齐到刚抓到的 Cookie**。
        // 原来只换 LoginCookies，Ttwid / SvWebId 还是登录前的旧值，
        // 于是请求头（Cookie）和 URL 参数（verifyFp/fp）对不上，
        // 服务端比对不一致就静默返回空 —— 表现就是"登录了但评论/主页全空"。
        string ttwid = session.CookieValue("ttwid");
        string svWebId = session.CookieValue("s_v_web_id");
        string uifid = session.CookieValue("UIFID");

        if (ttwid.Length > 0) session.Ttwid = ttwid;
        if (svWebId.Length > 0) session.SvWebId = svWebId;
        if (uifid.Length > 0) session.Uifid = uifid;

        AppLog.Write($"登录后同步设备标识：ttwid {ttwid.Length} 字符，s_v_web_id {svWebId.Length} 字符，UIFID {uifid.Length} 字符");

        // 登录窗口会顺手把浏览器真实 webid 写进 data/webid.txt，
        // 这里必须重读——否则强校验接口（主页/详情）还拿着旧 webid，会返回空 body。
        _client.Profile.RefreshBrowserWebId();

        // 记下"这套登录态绑定的是哪个 webid"。下次启动如果发现 webid 变了，
        // 说明服务端那边的「账号↔设备」绑定已经失效，要提醒重新登录。
        session.LoginWebId = _client.Profile.BrowserWebId;
        session.Save();

        _client.ResetLoginExpiredFlag();
        // 换账号了：缓存的 sec_uid / 收藏夹 id 都是上一个人的，必须清
        _client.ClearSelfIdentity();
        _likesFeed.Items.Clear();
        _likesFeed.Presented.Clear();
        _likesFeed.Index = -1;
        _likesFeed.Cursor = "0";
        _likesFeed.HasMore = true;
        _collectFeed.Items.Clear();
        _collectFeed.Presented.Clear();
        _collectFeed.Index = -1;
        _collectFeed.Cursor = "0";
        _collectFeed.HasMore = true;
        _browserSyncTried = false;                    // 新凭据，允许以后再同步一次
        _emptyStreak = 0;                             // 空计数必须清零，否则一登录就被判过期
        _commentCooldownUntil = DateTime.MinValue;    // 限流冷却也清掉
        _lastHealthCheck = DateTime.MinValue;
        LoginHealth.Set(LoginHealth.State.Unknown);   // 等下次加载视频时重新检查
        SetStatus("登录成功，正在刷新推荐…");
        await LoadFeedAsync(reset: true);
        return true;
    }

    private void HandleLogout()
    {
        var session = _client.Session;
        if (session is null) return;

        session.LoginCookies = "";
        session.Uifid = "";
        session.Save();

        // 登录窗口用的是持久化的 WebView2 用户目录，不清掉的话
        // 下次点"扫码登录"页面还是登录状态 → 窗口一闪就自动关掉，根本没机会扫码。
        ClearWebViewProfile();
        SetStatus("已退出登录");
    }

    /// <summary>清掉内置浏览器的登录状态（退出登录时用）。</summary>
    private static void ClearWebViewProfile()
    {
        try
        {
            string dir = DouyinDesktop.Core.DouyinPaths.WebViewDirectory;
            if (!Directory.Exists(dir)) return;

            // Cookie / 缓存都在这些子目录里；被占用时删不掉，忽略即可
            foreach (string sub in new[] { "EBWebView", "Default" })
            {
                string path = Path.Combine(dir, sub);
                if (!Directory.Exists(path)) continue;
                try { Directory.Delete(path, recursive: true); }
                catch (Exception ex) { AppLog.Write($"清理浏览器数据失败（{sub}）：{ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("清理浏览器数据失败：" + ex.Message);
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_adjustingState) return;

        // 双击标题栏时 WindowChrome 会把窗口设成 Maximized（会盖住任务栏），
        // 拦下来转成自定义最大化
        if (WindowState == WindowState.Maximized)
        {
            _adjustingState = true;
            WindowState = WindowState.Normal;
            _adjustingState = false;

            if (!_maximized) ToggleMaximize();
            return;
        }

        LayoutVideo();
    }

    // ================= 收尾 =================

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _prefetchCts?.Cancel();
        _danmakuCts?.Cancel();
        try { _overlay?.Close(); } catch { /* 已经关了 */ }

        // 退出前把现场存准（绕过 2 秒节流）
        if (!_authorMode && !_followMode && _items.Count > 0 && _index >= 0)
            LastSession.Save(_index, _items);

        try { await _proxy.DisposeAsync(); } catch { /* 收尾不抛 */ }
        if (_mpv is null) return;

        // mpv 是独立进程，不显式 quit 会留在后台
        e.Cancel = true;
        var mpv = _mpv;
        _mpv = null;
        try { await mpv.DisposeAsync(); } catch { /* 忽略 */ }
        Close();
    }

    // ================= 工具 =================

    private static string Fmt(double sec)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        int s = (int)sec;
        return s >= 3600
            ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}"
            : $"{s / 60}:{s % 60:00}";
    }
}

/// <summary>找 mpv.exe：先看环境变量，再从程序目录往上找 assets/mpv。</summary>
internal static class MpvLocator
{
    public static string Find()
    {
        string? env = Environment.GetEnvironmentVariable("DY_MPV");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            string p = Path.Combine(dir.FullName, "assets", "mpv", "mpv.exe");
            if (File.Exists(p)) return p;
        }

        throw new FileNotFoundException(
            "找不到 mpv.exe。在项目根目录运行 scripts\\fetch-mpv.ps1 下载，或设置环境变量 DY_MPV 指向它。");
    }
}
