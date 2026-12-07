using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using UartTerminal.Core.Config;
using UartTerminal.Core.Terminal;
using UartTerminal.Mcp;

namespace UartTerminal;

/// <summary>
/// 탭 호스트 창(Tier A + 화면 분할). 여러 UART 문서(<see cref="UartDocumentView"/>)를 탭 헤더로 관리하고,
/// 콘텐츠는 <c>ContentHost</c> 가 직접 렌더한다 — 탭 모드(활성 1개) 또는 분할 모드(격자 배치).
/// 문서는 TabItem.Tag 에 보관하며, 탭을 다른 창으로 옮기거나 분할해도 같은 프로세스 내 reparent 라
/// 시리얼 연결/ MCP 가 유지된다. 메인/떠다니는 창 모두 이 클래스의 인스턴스다.
/// </summary>
public partial class ShellWindow : Window
{
    private sealed class TabHooks
    {
        public required TextBlock HeaderText;
        public required Ellipse HeaderDot;
        public required Action Title;
        public required Action<string> Status;
        public required Action<string> Metrics;
        public required Action Mcp;
    }

    // 색은 팔레트(Themes/Palette.Dark.xaml)에만 둔다. 예전에는 같은 값을 여기 복사해 놨는데,
    // 팔레트를 고쳐도 이쪽은 옛 색을 계속 써서 패널 경계·상태 점이 배경에 묻어 있었다.
    private static Brush AccentBrush => Theme.Brush("Accent");
    private static Brush PanelBorderInactive => Theme.Brush("PanelBorderInactive");
    private static Brush PanelHeaderBg => Theme.Brush("PanelHeaderBg");
    private static Brush ContentBg => Theme.Brush("ContentBg");
    private static Brush DotConnected => Theme.Brush("DotConnected");
    private static Brush DotIdle => Theme.Brush("DotIdle");
    private static Brush DotReconnecting => Theme.Brush("DotReconnecting");
    private static Brush DotReleased => Theme.Brush("DotReleased");
    private static Brush TitleActiveFg => Theme.Brush("TitleActiveFg");
    private static Brush TitleInactiveFg => Theme.Brush("TitleInactiveFg");
    private static Brush ConnectedFg => Theme.Brush("TitleActiveFg");
    private static Brush DisconnectedFg => Theme.Brush("TitleInactiveFg");

    public static ShellWindow? Primary { get; private set; }

    /// <summary>
    /// 제목 줄 꼬리("UartTerminal v1.15.0"). 창이 여럿 떠 있거나 구버전을 함께 띄웠을 때
    /// 어느 것인지 바로 구분하게 한다. 버전은 언어와 무관하므로 한 번만 계산해 둔다.
    /// </summary>
    private static readonly string AppTitle = $"UartTerminal v{AboutDialog.AppVersion}";

    private readonly AppState _state;
    private readonly CommandStore _commands;
    private readonly SessionStore _sessions;
    private readonly Core.Parsing.ParserStore _parsers;
    private readonly bool _isPrimary;
    private readonly Dictionary<TabItem, TabHooks> _hooks = new();

    // 화면 분할 레이아웃(툴바 아이콘/메뉴와 1:1). Single=분할 안 함.
    private enum SplitLayout { Single, Columns, Rows, Grid }
    private SplitLayout _split = SplitLayout.Single;
    private bool IsSplit => _split != SplitLayout.Single;

    // 분할 렌더 시 패널 구성요소 참조(재렌더 없이 하이라이트/타이틀 갱신)
    private readonly Dictionary<UartDocumentView, Border> _panelBorders = new();
    private readonly Dictionary<UartDocumentView, TextBlock> _panelTitleTexts = new();
    private readonly Dictionary<UartDocumentView, Ellipse> _panelDots = new();

    public ShellWindow(AppState state, CommandStore commands, SessionStore sessions,
                       Core.Parsing.ParserStore parsers, bool isPrimary)
    {
        InitializeComponent();
        _state = state;
        _commands = commands;
        _sessions = sessions;
        _parsers = parsers;
        _isPrimary = isPrimary;
        if (isPrimary) Primary = this;

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseWheel += OnPreviewMouseWheel;
        Loaded += OnLoaded;
        Closing += OnClosing;
        // 정적 이벤트 구독 — OnClosing 에서 반드시 해지한다(창이 닫혀도 살아남으면 누수).
        Loc.Changed += OnLanguageChanged;
        Mcp.McpHost.StateChanged += RefreshMcpChrome;

        Tabs.PreviewMouseLeftButtonDown += Tabs_DragDown;
        Tabs.PreviewMouseMove += Tabs_DragMove;
        Tabs.PreviewMouseLeftButtonUp += Tabs_DragUp;
    }

    // ── 문서/탭 접근 ─────────────────────────────────────────────────────────────

    private static UartDocumentView? DocOf(TabItem ti) => ti.Tag as UartDocumentView;
    private UartDocumentView? ActiveDoc => (Tabs.SelectedItem as TabItem)?.Tag as UartDocumentView;
    private TabItem? TabOf(UartDocumentView doc) =>
        Tabs.Items.OfType<TabItem>().FirstOrDefault(t => ReferenceEquals(t.Tag, doc));
    internal IEnumerable<UartDocumentView> AllDocs() =>
        Tabs.Items.OfType<TabItem>().Select(DocOf).Where(d => d is not null)!.Cast<UartDocumentView>();

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        MenuAutoReconnect.IsChecked = _state.AutoReconnect;
        MenuCommandBar.IsChecked = _state.ShowCommandBar;
        MenuDiagCapture.IsChecked = _state.DiagCapture;
        MenuTimestamps.IsChecked = _state.ShowTimestamps;
        MenuResetOnOpen.IsChecked = _state.ResetOnOpen;
        SyncNewlineChrome();
        SyncLanguageChrome();
        if (_isPrimary)
        {
            RestoreWindowBounds();
            NewTab();
            if (Tabs.Items.Count == 0) Close();
        }
        else
        {
            CascadeFromPrimary();
        }
    }

    // ── 탭 생성/부착 ────────────────────────────────────────────────────────────

    private void NewTab()
    {
        // 속도는 포트별 기억(없으면 115200). 다른 포트를 고르면 창이 그 포트의 기억으로 바꾼다.
        var dlg = new PortSelectDialog(_state.LastPort, _state.BaudFor(_state.LastPort), _sessions,
                                       preselectResetOnOpen: _state.ResetOnOpen,
                                       baudForPort: _state.BaudFor) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedPort is not { } port)
            return;

        var doc = new UartDocumentView(_state, _commands, _sessions, _parsers);
        var ti = new TabItem { Tag = doc };
        AttachTab(ti, doc);
        Tabs.Items.Add(ti);
        Tabs.SelectedItem = ti;
        doc.ConnectTo(port, dlg.SelectedBaud, dlg.SelectedResetOnOpen,
                      dlg.SelectedNewlineRx, dlg.SelectedNewlineTx);
        // 세션 값 적용은 연결 <b>뒤에</b> — 앞에 두면 "세션의 그룹이 없다" 는 안내가
        // 곧바로 오는 "연결됨" 상태 메시지에 덮여 사용자가 볼 기회가 없다.
        doc.ApplySession(dlg.SelectedSessionName, dlg.SelectedCommandGroup,
                         dlg.SelectedLogFolder, dlg.SelectedMcpOnOpen);
        RenderContent();
        RefreshChrome();   // 자동으로 켠 MCP 가 메뉴 체크·상태바에 즉시 반영되게
        doc.FocusTerminal();
    }

    private void AttachTab(TabItem ti, UartDocumentView doc)
    {
        var (header, text, dot) = BuildHeader(ti);
        ti.Header = header;
        UpdateHeaderText(text, dot, doc);

        var hooks = new TabHooks
        {
            HeaderText = text,
            HeaderDot = dot,
            Title = () => { UpdateHeaderText(text, dot, doc); UpdatePanelTitle(doc); if (ReferenceEquals(ActiveDoc, doc)) RefreshChrome(); },
            Status = s => { if (ReferenceEquals(ActiveDoc, doc)) { StatusText.Text = s; SyncStatusLink(); } },
            Metrics = _ => { if (ReferenceEquals(ActiveDoc, doc)) SyncMetrics(doc); },
            Mcp = () => { if (ReferenceEquals(ActiveDoc, doc)) RefreshMcpChrome(); },
        };
        doc.TitleChanged += hooks.Title;
        doc.StatusChanged += hooks.Status;
        doc.MetricsChanged += hooks.Metrics;
        doc.McpStateChanged += hooks.Mcp;
        _hooks[ti] = hooks;
    }

    private void DetachTabHooks(TabItem ti)
    {
        if (_hooks.TryGetValue(ti, out var h) && DocOf(ti) is { } doc)
        {
            doc.TitleChanged -= h.Title;
            doc.StatusChanged -= h.Status;
            doc.MetricsChanged -= h.Metrics;
            doc.McpStateChanged -= h.Mcp;
        }
        _hooks.Remove(ti);
    }

    private (FrameworkElement header, TextBlock text, Ellipse dot) BuildHeader(TabItem ti)
    {
        var panel = new DockPanel { LastChildFill = true };

        var close = new Button
        {
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("TabCloseButton"),
        };
        close.SetBinding(ToolTipProperty, Loc.Bind("Tip.CloseTab")); // 대입하면 탭 생성 시 언어로 굳는다
        close.Click += (_, _) => CloseTab(ti);
        DockPanel.SetDock(close, Dock.Right);

        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Fill = DotIdle,
        };

        // 점은 7px 이라 그대로는 못 누른다 — 투명한 18px 판으로 감싸 클릭 영역을 넓힌다.
        // (Background 가 없으면 Border 는 히트 테스트에서 빠져 클릭이 오지 않는다.)
        var dotHit = new Border
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(-4, 0, 4, 0),   // 감싸면서 늘어난 폭을 상쇄해 기존 간격을 유지
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = dot,
        };
        dotHit.SetBinding(ToolTipProperty, Loc.Bind("Tip.ToggleConnection"));
        // Preview + Handled: 탭 선택(마우스 다운)보다 먼저 잡아 '점 클릭 = 연결 토글' 만 일어나게 한다.
        // 대신 그 탭을 활성으로 만든다 — 상태 메시지가 활성 탭 것만 상태바에 보이기 때문.
        dotHit.PreviewMouseLeftButtonDown += (_, ev) =>
        {
            ev.Handled = true;
            Tabs.SelectedItem = ti;
            DocOf(ti)?.ToggleConnection();
        };
        DockPanel.SetDock(dotHit, Dock.Left);

        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

        panel.Children.Add(close);
        panel.Children.Add(dotHit);
        panel.Children.Add(text);

        // Header 는 바인딩으로 걸어 언어 전환을 따라오게 한다(대입하면 그 시점 언어로 굳는다).
        var cm = new ContextMenu();
        var miDetach = new MenuItem();
        miDetach.SetBinding(MenuItem.HeaderProperty, Loc.Bind("Ctx.Detach"));
        miDetach.Click += (_, _) => DetachTab(ti);
        var miMerge = new MenuItem();
        miMerge.SetBinding(MenuItem.HeaderProperty, Loc.Bind("Ctx.Merge"));
        miMerge.Click += (_, _) => MergeTab(ti);
        var miClose = new MenuItem();
        miClose.SetBinding(MenuItem.HeaderProperty, Loc.Bind("Ctx.CloseTab"));
        miClose.Click += (_, _) => CloseTab(ti);
        cm.Items.Add(miDetach);
        cm.Items.Add(miMerge);
        cm.Items.Add(miClose);
        panel.ContextMenu = cm;

        return (panel, text, dot);
    }

    /// <summary>연결 상태 점 색: 연결됨=초록, AI 양보=보라, 재연결 대기=호박, 끊김=회색.</summary>
    private static Brush DotFor(UartDocumentView doc) =>
        doc.IsConnected ? DotConnected
        : doc.IsPortReleased ? DotReleased
        : doc.IsReconnecting ? DotReconnecting
        : DotIdle;

    private static void UpdateHeaderText(TextBlock text, Ellipse dot, UartDocumentView doc)
    {
        text.Text = doc.TabLabel;
        text.Foreground = doc.IsConnected ? ConnectedFg : DisconnectedFg;
        dot.Fill = DotFor(doc);
    }

    // ── 콘텐츠 렌더(탭/분할) ─────────────────────────────────────────────────────

    private void RenderContent()
    {
        var docs = AllDocs().ToList();
        foreach (var d in docs) DetachViewFromParent(d);
        ContentHost.Children.Clear();
        _panelBorders.Clear();
        _panelTitleTexts.Clear();
        _panelDots.Clear();

        if (docs.Count == 0) return;

        if (!IsSplit)
        {
            var doc = ActiveDoc ?? docs[0];
            DetachViewFromParent(doc);
            ContentHost.Children.Add(doc);
            return;
        }

        var (rows, cols) = ComputeLayout(docs.Count);
        var grid = new Grid();
        const double SplitterSize = 6;

        // 콘텐츠 트랙(Star) 사이에 스플리터 트랙(고정 6px)을 끼워 넣는다: [콘텐츠, 스플리터, 콘텐츠, …]
        // → 콘텐츠는 짝수 인덱스, 스플리터는 홀수 인덱스 트랙에 위치.
        for (int c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (c < cols - 1) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SplitterSize) });
        }
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            if (r < rows - 1) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SplitterSize) });
        }

        int totalCols = grid.ColumnDefinitions.Count;
        int totalRows = grid.RowDefinitions.Count;

        for (int i = 0; i < docs.Count; i++)
        {
            var panel = BuildPanel(docs[i]);
            Grid.SetRow(panel, (i / cols) * 2);
            Grid.SetColumn(panel, (i % cols) * 2);
            grid.Children.Add(panel);
        }

        // 세로 경계(열 사이) — 좌우 크기 조절
        for (int c = 1; c < totalCols; c += 2)
        {
            int index = c;
            var thumb = new Thumb { Style = (Style)FindResource("SplitterThumb"), Cursor = Cursors.SizeWE };
            thumb.DragDelta += (_, e) => DragSplit(grid, columns: true, index, e.HorizontalChange);
            Grid.SetColumn(thumb, c);
            Grid.SetRow(thumb, 0);
            Grid.SetRowSpan(thumb, totalRows);
            grid.Children.Add(thumb);
        }
        // 가로 경계(행 사이) — 상하 크기 조절
        for (int r = 1; r < totalRows; r += 2)
        {
            int index = r;
            var thumb = new Thumb { Style = (Style)FindResource("SplitterThumb"), Cursor = Cursors.SizeNS };
            thumb.DragDelta += (_, e) => DragSplit(grid, columns: false, index, e.VerticalChange);
            Grid.SetRow(thumb, r);
            Grid.SetColumn(thumb, 0);
            Grid.SetColumnSpan(thumb, totalCols);
            grid.Children.Add(thumb);
        }
        ContentHost.Children.Add(grid);
    }

    /// <summary>분할 패널이 경계 끌기로 줄어들 수 있는 최소 크기. 0 까지 줄면 패널이 사라진 것처럼 보인다.</summary>
    private const double MinSplitPanel = 120;

    /// <summary>
    /// 분할 경계를 끌어 양옆(위아래) 두 칸의 크기를 바꾼다.
    ///
    /// GridSplitter 를 쓰지 않는 이유: 드래그 중 두 칸 크기의 합이 시작 때와 조금이라도 다르면
    /// GridSplitter 는 드래그를 취소하고 <b>시작 때 크기로 되돌린다</b>(마우스 캡처를 잃어도 같다).
    /// 화면 배율에 맞춘 픽셀 반올림만으로도 합이 1픽셀 어긋날 수 있어,
    /// 비율을 많이 바꾸면 경계가 시작 위치로 튀어 돌아갔다.
    /// 여기서는 되돌리는 경로 없이 현재 크기에 변화량만 더한다.
    ///
    /// 모든 콘텐츠 칸을 현재 실제 크기의 Star 로 다시 적는다. 그러면 Star 한 단위가 1픽셀이 되어
    /// 두 칸만 정확히 바꿀 수 있고, 창 크기를 바꾸면 지금 비율대로 함께 늘고 준다.
    /// </summary>
    private static void DragSplit(Grid grid, bool columns, int splitter, double change)
    {
        int count = columns ? grid.ColumnDefinitions.Count : grid.RowDefinitions.Count;
        double Actual(int i) => columns ? grid.ColumnDefinitions[i].ActualWidth : grid.RowDefinitions[i].ActualHeight;
        void SetStar(int i, double size)
        {
            var len = new GridLength(Math.Max(size, 1), GridUnitType.Star);
            if (columns) grid.ColumnDefinitions[i].Width = len;
            else grid.RowDefinitions[i].Height = len;
        }

        double before = Actual(splitter - 1), after = Actual(splitter + 1);
        // 이미 최소보다 작은 칸(창이 아주 좁을 때)을 억지로 키우지는 않는다.
        double minBefore = Math.Min(MinSplitPanel, before), minAfter = Math.Min(MinSplitPanel, after);
        change = Math.Clamp(change, minBefore - before, after - minAfter);
        if (change == 0) return;

        for (int i = 0; i < count; i += 2) SetStar(i, Actual(i));   // 콘텐츠 칸은 짝수 인덱스
        SetStar(splitter - 1, before + change);
        SetStar(splitter + 1, after - change);
    }

    private Border BuildPanel(UartDocumentView doc)
    {
        bool active = ReferenceEquals(ActiveDoc, doc);
        var mono = (FontFamily)FindResource("MonoFont");

        var border = new Border
        {
            Margin = new Thickness(2),
            // 두께는 활성/비활성 무관하게 고정 — 활성 전환 시 내부 폭이 변해 터미널이 reflow(글자 이동)되는 것 방지.
            // 하이라이트는 색상으로만 표현한다.
            BorderThickness = new Thickness(2),
            BorderBrush = active ? AccentBrush : PanelBorderInactive,
            Background = ContentBg,
        };

        var dock = new DockPanel { LastChildFill = true };

        var dot = new Ellipse
        {
            Width = 6, Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Fill = DotFor(doc),
        };
        // 탭 머리와 같은 규칙 — 점을 누르면 연결 해제/재연결(작아서 투명 판으로 클릭 영역을 넓힌다)
        var dotHit = new Border
        {
            Width = 18, Height = 18, Margin = new Thickness(-6, 0, 1, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = dot,
        };
        dotHit.SetBinding(ToolTipProperty, Loc.Bind("Tip.ToggleConnection"));
        dotHit.PreviewMouseLeftButtonDown += (_, ev) => { ev.Handled = true; doc.ToggleConnection(); };

        var title = new TextBlock
        {
            Text = doc.TabLabel,
            FontFamily = mono,
            FontSize = (double)FindResource("Font.Caption"),
            FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
            Foreground = active ? TitleActiveFg : TitleInactiveFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var titleInner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(11, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleInner.Children.Add(dotHit);
        titleInner.Children.Add(title);

        var titleBar = new Border
        {
            Background = PanelHeaderBg,
            Height = 26,
            BorderBrush = PanelBorderInactive,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = titleInner,
        };
        DockPanel.SetDock(titleBar, Dock.Top);
        dock.Children.Add(titleBar);

        DetachViewFromParent(doc);
        dock.Children.Add(doc);

        border.Child = dock;
        // PreviewMouseDown 은 터널링이라 클릭 대상(ComboBoxItem 등)보다 먼저 실행된다.
        // 여기서 무조건 터미널로 포커스를 옮기면 열려 있던 드롭다운이 닫혀 항목 선택이 취소됐다
        // (CMD 그룹을 바꿀 수 없던 원인 — 진단 로그로 확인: 항목을 누른 시점에 이미 열림=False,
        //  MouseUp 은 팝업이 사라진 자리 아래의 입력창이 받았다).
        border.PreviewMouseDown += (_, ev) =>
            ActivatePanel(doc, focusTerminal: !IsInteractiveSource(ev.OriginalSource));

        _panelBorders[doc] = border;
        _panelTitleTexts[doc] = title;
        _panelDots[doc] = dot;
        return border;
    }

    private (int rows, int cols) ComputeLayout(int n)
    {
        if (n <= 1) return (1, 1);
        switch (_split)
        {
            case SplitLayout.Columns: return (1, n); // 모두 좌우로(열)
            case SplitLayout.Rows: return (n, 1);    // 모두 상하로(행)
            default:                                  // Grid: 균형 격자(ceil√n)
                int cols = (int)Math.Ceiling(Math.Sqrt(n));
                int rows = (int)Math.Ceiling((double)n / cols);
                return (rows, cols);
        }
    }

    /// <summary>
    /// 분할 패널을 활성화한다. <paramref name="focusTerminal"/> 이 false 면 포커스를 건드리지 않는다 —
    /// 콤보 드롭다운·입력창처럼 <b>스스로 포커스를 가져야 하는 컨트롤</b>을 클릭한 경우다.
    /// </summary>
    private void ActivatePanel(UartDocumentView doc, bool focusTerminal = true)
    {
        var ti = TabOf(doc);
        if (ti is not null) Tabs.SelectedItem = ti; // 탭 동기화(SelectionChanged 에서 하이라이트/포커스)
        UpdateSplitHighlights();
        if (focusTerminal) doc.FocusTerminal();
    }

    /// <summary>
    /// 클릭 대상이 자기 포커스를 필요로 하는 컨트롤인지(그 안이면 터미널로 포커스를 빼앗지 않는다).
    /// <b>논리</b> 트리를 올라간다 — 콤보 드롭다운 항목은 자체 팝업 창에 떠서 visual 조상이 끊기지만,
    /// 논리 부모를 따라가면 ComboBox 까지 도달한다.
    /// </summary>
    private static bool IsInteractiveSource(object? source)
    {
        var d = source as DependencyObject;
        for (int hop = 0; d is not null && hop < 40; hop++)
        {
            if (d is ComboBox or System.Windows.Controls.Primitives.TextBoxBase
                  or System.Windows.Controls.Primitives.ButtonBase or MenuItem)
                return true;
            d = LogicalTreeHelper.GetParent(d)
                ?? (d is FrameworkElement fe ? fe.TemplatedParent ?? VisualTreeHelper.GetParent(d) : null);
        }
        return false;
    }

    private void UpdateSplitHighlights()
    {
        foreach (var (doc, border) in _panelBorders)
        {
            bool active = ReferenceEquals(ActiveDoc, doc);
            border.BorderBrush = active ? AccentBrush : PanelBorderInactive; // 색상만 변경(두께 고정 — reflow 방지)
            if (_panelTitleTexts.TryGetValue(doc, out var tx))
            {
                tx.Foreground = active ? TitleActiveFg : TitleInactiveFg;
                tx.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
            }
        }
    }

    private void UpdatePanelTitle(UartDocumentView doc)
    {
        if (_panelTitleTexts.TryGetValue(doc, out var tx)) tx.Text = doc.TabLabel;
        if (_panelDots.TryGetValue(doc, out var dot)) dot.Fill = DotFor(doc);
    }

    private static void DetachViewFromParent(UartDocumentView doc)
    {
        switch (doc.Parent)
        {
            case Panel p: p.Children.Remove(doc); break;
            case Decorator d: d.Child = null; break;
            case ContentControl c: c.Content = null; break;
            case ContentPresenter cp: cp.Content = null; break;
        }
    }

    // ── 탭 닫기 ──────────────────────────────────────────────────────────────────

    private void CloseTab(TabItem ti)
    {
        var doc = DocOf(ti);
        DetachTabHooks(ti);
        if (doc is not null) DetachViewFromParent(doc);
        Tabs.Items.Remove(ti);
        doc?.CloseDocument();
        if (Tabs.Items.Count == 0) { Close(); return; }
        RenderContent();
        RefreshChrome();
    }

    private void CloseActiveTab()
    {
        if (Tabs.SelectedItem is TabItem ti) CloseTab(ti);
    }

    // ── 분리 / 합치기 ────────────────────────────────────────────────────────────

    private void DetachTab(TabItem ti)
    {
        if (Tabs.Items.Count < 2)
        {
            StatusText.Text = Loc.S("Shell.OnlyOneTab");
            return;
        }
        var floatWin = new ShellWindow(_state, _commands, _sessions, _parsers, isPrimary: false);
        floatWin.Show();
        MoveTab(ti, floatWin);
        floatWin.Activate();
    }

    private void MergeTab(TabItem ti)
    {
        if (_isPrimary || Primary is null)
        {
            StatusText.Text = Loc.S("Shell.AlreadyMain");
            return;
        }
        MoveTab(ti, Primary);
        Primary.Activate();
    }

    private void MoveTab(TabItem ti, ShellWindow target)
    {
        if (DocOf(ti) is not { } doc) return;
        DetachTabHooks(ti);
        DetachViewFromParent(doc);
        Tabs.Items.Remove(ti);
        RenderContent();
        RefreshChrome();
        target.AdoptTab(ti, doc);
        if (Tabs.Items.Count == 0 && !_isPrimary) Close();
    }

    private void AdoptTab(TabItem ti, UartDocumentView doc)
    {
        AttachTab(ti, doc);
        Tabs.Items.Add(ti);
        Tabs.SelectedItem = ti;
        RenderContent();
        RefreshChrome();
        doc.FocusTerminal();
    }

    // ── 탭 전환 / 크롬 ───────────────────────────────────────────────────────────

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Tabs)) return;
        if (IsSplit) UpdateSplitHighlights();
        else RenderContent();
        RefreshChrome();
        ActiveDoc?.FocusTerminal();
    }

    private void RefreshChrome()
    {
        var doc = ActiveDoc;
        Title = doc is null ? AppTitle : $"{doc.Title} - {AppTitle}";
        StatusText.Text = doc?.StatusMessage ?? "";
        SyncStatusLink();
        SyncMetrics(doc);
        ConnDot.Fill = doc is not null ? DotFor(doc) : DotIdle;
        SyncSplitChrome();
        MenuAutoReconnect.IsChecked = _state.AutoReconnect;
        MenuCommandBar.IsChecked = _state.ShowCommandBar;
        // 탭별 값이므로 활성 탭을 따른다(탭이 없으면 마지막으로 쓴 기본값).
        MenuResetOnOpen.IsChecked = doc?.ResetOnOpen ?? _state.ResetOnOpen;
        SyncNewlineChrome();
        SyncLanguageChrome();
        RefreshMcpChrome();
    }

    /// <summary>
    /// 상태 메시지가 파일을 가리키면(로깅 시작/정지) 상태바를 <b>클릭 가능한 링크</b>로 만든다 —
    /// 로그를 켜자마자 "그 파일이 어디 있지" 를 위해 탐색기를 따로 여는 왕복을 없앤다.
    /// 링크가 아닐 때는 밑줄·손모양·툴팁을 모두 되돌린다(평소 상태바가 클릭될 것처럼 보이면 안 된다).
    /// </summary>
    private void SyncStatusLink()
    {
        string? path = ActiveDoc?.StatusLinkPath;
        bool link = !string.IsNullOrEmpty(path);

        StatusText.Cursor = link ? Cursors.Hand : null;
        StatusText.TextDecorations = link ? TextDecorations.Underline : null;
        StatusText.ToolTip = link ? Loc.S("Status.OpenFolderTip") : null;
    }

    /// <summary>상태바의 로그 경로 클릭 → 탐색기에서 그 파일을 선택한 채 폴더를 연다.</summary>
    /// <summary>상태바 오른쪽 지표. "포트  속도" 는 누를 수 있게 따로 그린다(연결돼 있을 때만).</summary>
    private void SyncMetrics(UartDocumentView? doc)
    {
        string? label = doc?.ConnectionLabel;
        BaudText.Text = label ?? "";
        BaudText.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        MetricsText.Text = doc?.MetricsMessage ?? "";
    }

    /// <summary>
    /// 상태바의 "COM27  460800 8N1" 을 누르면 속도 목록을 위로 펼친다.
    /// 고르면 그 탭이 같은 포트를 새 속도로 다시 연다.
    /// 전에는 열린 포트의 속도를 바꾸려면 [재연결] 창을 거쳐야 했는데, 그 길을 몰라 막혔다.
    /// </summary>
    private void BaudText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ActiveDoc is not { IsConnected: true } doc) return;
        e.Handled = true;

        var menu = new ContextMenu { PlacementTarget = BaudText, Placement = PlacementMode.Top };
        // 지금 속도가 표준 목록에 없으면(직접 입력한 값) 목록에 끼워 체크해 보인다.
        foreach (int baud in Core.Serial.BaudRates.Common.Append(doc.Baud).Distinct().Order())
        {
            int pick = baud;
            var item = new MenuItem { Header = pick.ToString(), IsChecked = pick == doc.Baud };
            item.Click += (_, _) => doc.ChangeBaud(pick);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Header = Loc.S("Status.BaudCustom") };
        custom.Click += (_, _) =>
        {
            string? text = TextPromptDialog.Ask(this, Loc.S("Status.BaudCustomTitle"),
                                                Loc.S("Status.BaudCustomPrompt"), doc.Baud.ToString());
            if (text is null) return;
            if (Core.Serial.BaudRates.TryParse(text, out int value)) doc.ChangeBaud(value);
            else StatusText.Text = Loc.F("Status.BaudInvalid", text);
        };
        menu.Items.Add(custom);
        menu.IsOpen = true;
    }

    private void StatusText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ActiveDoc?.StatusLinkPath is not { Length: > 0 } path) return;
        RevealInExplorer(path);
    }

    /// <summary>
    /// 파일이 남아 있으면 <c>/select,</c> 로 그 파일을 고른 채 열고, 지워졌으면 폴더만 연다.
    /// 경로는 항상 <b>따옴표로 감싸</b> 넘긴다 — 공백이 있는 폴더(바탕 화면 하위 등)에서 인자가 쪼개진다.
    /// </summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }
            // System.Windows.Shapes.Path 와 이름이 겹쳐 정규화해 쓴다(이 파일은 도형 Path 도 쓴다)
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagLog.Warn($"로그 폴더 열기 실패: {ex.Message}");
        }
    }

    private void RefreshMcpChrome()
    {
        var doc = ActiveDoc;
        MenuMcpEnabled.IsChecked = doc?.McpEnabled ?? false;
        MenuMcpReadOnly.IsChecked = doc?.McpReadOnly ?? false;
        // 파싱 패널 체크도 여기서 — 문서가 McpStateChanged 를 '탭 크롬 갱신' 신호로 재사용한다.
        MenuParsePanel.IsChecked = doc?.ParsePanelVisible ?? false;
        BtnParsePanel.IsChecked = doc?.ParsePanelVisible ?? false;

        // 색은 테마에서 읽는다. 예전에는 여기서 new SolidColorBrush(0xD7BA7D) 처럼 코드에 박아
        // 라이트 테마에서 1.8:1 이 되어 '읽기 전용' 안전 표시가 상태바에서 사라졌다.
        if (doc is null || !doc.McpEnabled)
        {
            McpStatusText.Text = Loc.S("Status.McpOff");
            McpStatusText.Foreground = Theme.Brush("TextFaint");
            McpStatusText.ToolTip = null;
        }
        else
        {
            McpStatusText.Text = Loc.F(doc.McpReadOnly ? "Status.McpOnReadOnly" : "Status.McpOn", doc.PortName)
                                 + HttpSuffix();
            McpStatusText.Foreground = Theme.Brush(doc.McpReadOnly ? "Amber" : "Green");
            // "HTTP 막힘" 같은 짧은 꼬리표만으로는 무엇을 할지 모른다 — 마우스를 올리면 원인과 조치가 보인다.
            McpStatusText.ToolTip = Mcp.McpHost.HttpTroubleText();
        }
    }

    /// <summary>
    /// 상태 표시줄에 덧붙일 HTTP 엔드포인트 상태. 파이프 상태와 한 줄에 나란히 둔다 —
    /// 1단계에서는 둘이 <b>병행</b>이라 어느 쪽으로 붙었는지 눈으로 구분돼야 한다.
    /// </summary>
    private static string HttpSuffix() => Mcp.McpHost.Server switch
    {
        { State: Mcp.McpHttpState.Running } h => Loc.F("Status.McpHttpOn", h.Port),
        { State: Mcp.McpHttpState.PortInUse } h => Loc.F("Status.McpHttpInUse", h.Port),
        { State: Mcp.McpHttpState.PortBlocked } h => Loc.F("Status.McpHttpBlocked", h.Port),
        { State: Mcp.McpHttpState.Failed } => Loc.S("Status.McpHttpFailed"),
        _ => "",
    };

    // ── 전역 단축키 ──────────────────────────────────────────────────────────────

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // 아래 단축키는 모두 1회성 명령이다. 키 자동반복(약 30회/초)을 그대로 받으면
        // 탭이 여러 개 열리거나 명령 바가 깜빡이며 state.json 이 반복 재기록된다.
        // (type-through 의 화살표 반복 등은 이 창 핸들러가 아니라 문서 핸들러가 처리하므로 영향 없음.)
        if (e.IsRepeat) return;

        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Alt) != 0 && e.SystemKey == Key.N)
        { ActiveDoc?.ReconnectViaDialog(); e.Handled = true; return; }
        if ((mods & ModifierKeys.Alt) != 0 && e.SystemKey == Key.I)
        { ActiveDoc?.Disconnect(); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && e.Key == Key.T)
        { NewTab(); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && e.Key == Key.W)
        { CloseActiveTab(); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && e.Key == Key.F)
        { ActiveDoc?.ShowFind(); e.Handled = true; return; }
        // Alt+B: 명령 바 토글. Alt 계열이라 터미널 type-through(단독 Ctrl+문자 = 제어 바이트)를 잠식하지 않는다.
        if ((mods & ModifierKeys.Alt) != 0 && e.SystemKey == Key.B)
        { ToggleCommandBar(); e.Handled = true; return; }
        // Alt+R = 하드웨어 리셋, Alt+Shift+R = 부트로더 진입(ESP32 DTR/RTS 자동 리셋 회로).
        if ((mods & ModifierKeys.Alt) != 0 && e.SystemKey == Key.R)
        {
            if ((mods & ModifierKeys.Shift) != 0) BoardBootloader();
            else BoardHardReset();
            e.Handled = true;
            return;
        }
    }

    /// <summary>
    /// Ctrl+마우스휠 → 폰트 크기 조절(스크롤 대신). 마우스가 어디 있느냐로 대상이 갈린다 —
    /// 파싱 패널 위면 패널 배율, 그 밖이면 터미널 폰트. Ctrl 없으면 뷰가 스크롤 처리.
    /// </summary>
    private void OnPreviewMouseWheel(object? sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Delta == 0) return;
        ActiveDoc?.WheelFontZoom(e.Delta > 0 ? +1 : -1);
        e.Handled = true; // TerminalView 의 휠 스크롤로 전달되지 않게
    }

    // ── 메뉴 ─────────────────────────────────────────────────────────────────────

    private void NewTab_Click(object sender, RoutedEventArgs e) => NewTab();
    private void Reconnect_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ReconnectViaDialog();
    private void Disconnect_Click(object sender, RoutedEventArgs e) => ActiveDoc?.Disconnect();

    private void AutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        _state.AutoReconnect = MenuAutoReconnect.IsChecked;
        _state.Save();
        // 설정은 전역(_state)이므로 열린 모든 창의 메뉴 체크를 동기화하고,
        // 끄는 경우 모든 창의 진행 중 자동 재연결 대기를 즉시 취소한다(플로팅 창 포함).
        foreach (var w in Application.Current.Windows.OfType<ShellWindow>())
        {
            w.MenuAutoReconnect.IsChecked = _state.AutoReconnect;
            if (!_state.AutoReconnect)
                foreach (var d in w.AllDocs()) d.CancelAutoReconnect();
        }
    }
    // ── 보드 제어(ESP32 DTR/RTS 자동 리셋 회로) ─────────────────────────────────
    // 시퀀스는 100ms+50ms 대기가 있어 비동기다. 결과는 문서가 상태바로 보고하므로 여기서는 기다리지 않는다.

    private void HardReset_Click(object sender, RoutedEventArgs e) => BoardHardReset();
    private void Bootloader_Click(object sender, RoutedEventArgs e) => BoardBootloader();

    private void BoardHardReset() => _ = ActiveDoc?.HardResetAsync();
    private void BoardBootloader() => _ = ActiveDoc?.EnterBootloaderAsync();

    private void Flash_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ShowFlashDialog();

    /// <summary>
    /// '열 때 보드 리셋'은 속도처럼 <b>탭(연결)별</b> 값이다 — 보드마다 다르고 세션에 함께 저장된다.
    /// 그래서 전역 동기화(자동 재연결/타임스탬프 방식)를 하지 않고 활성 탭에만 적용한다.
    /// </summary>
    private void ResetOnOpen_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveDoc is not { } doc)
        {
            MenuResetOnOpen.IsChecked = _state.ResetOnOpen; // 탭이 없으면 되돌린다(허상 체크 방지)
            return;
        }
        doc.SetResetOnOpen(MenuResetOnOpen.IsChecked);
        RefreshChrome();
    }

    // ── 개행(New-line) 규약 ──────────────────────────────────────────────────────

    // 개행도 '열 때 보드 리셋'과 같은 탭별 접속 속성(장치마다 다르다) → 활성 탭에만 적용하고
    // 세션에 저장된다. _state 의 값은 새 탭/세션 없이 열 때의 기본값 역할만 한다.

    private void NewlineRx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !Enum.TryParse<ReceiveNewline>(tag, out var mode))
            return;
        if (ActiveDoc is { } doc) doc.SetReceiveNewline(mode);
        else { _state.NewlineRx = mode; _state.Save(); } // 탭이 없으면 기본값만 바꾼다
        SyncNewlineChrome();
    }

    private void NewlineTx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !Enum.TryParse<TransmitNewline>(tag, out var mode))
            return;
        if (ActiveDoc is { } doc) doc.SetTransmitNewline(mode);
        else { _state.NewlineTx = mode; _state.Save(); }
        SyncNewlineChrome();
    }

    /// <summary>개행 메뉴의 체크를 활성 탭 값과 동기화(라디오 동작). 탭이 없으면 기본값을 보여준다.</summary>
    private void SyncNewlineChrome()
    {
        var doc = ActiveDoc;
        var rx = doc?.NewlineRx ?? _state.NewlineRx;
        var tx = doc?.NewlineTx ?? _state.NewlineTx;
        MenuRxCrLf.IsChecked = rx == ReceiveNewline.CrLf;
        MenuRxLf.IsChecked = rx == ReceiveNewline.Lf;
        MenuRxCr.IsChecked = rx == ReceiveNewline.Cr;
        MenuRxAuto.IsChecked = rx == ReceiveNewline.Auto;
        MenuTxCr.IsChecked = tx == TransmitNewline.Cr;
        MenuTxCrLf.IsChecked = tx == TransmitNewline.CrLf;
        MenuTxLf.IsChecked = tx == TransmitNewline.Lf;
    }

    private void SaveSession_Click(object sender, RoutedEventArgs e) => ActiveDoc?.SaveCurrentAsSession();

    private void ManageSessions_Click(object sender, RoutedEventArgs e)
    {
        var apply = SessionManagerDialog.ShowManager(_sessions, _commands, this, ActiveDoc?.SessionName);
        if (apply is null) return;

        // 탭이 없으면 새로 만들어 적용한다 — 세션을 더블클릭했는데 아무 일도 안 나면 고장으로 보인다.
        var doc = ActiveDoc;
        if (doc is null)
        {
            doc = new UartDocumentView(_state, _commands, _sessions, _parsers);
            var ti = new TabItem { Tag = doc };
            AttachTab(ti, doc);
            Tabs.Items.Add(ti);
            Tabs.SelectedItem = ti;
            RenderContent();
        }

        doc.ApplySessionProfile(apply);
        RefreshChrome();   // 세션이 켠 MCP 가 메뉴 체크·상태바에 즉시 반영되게
        doc.FocusTerminal();
    }
    private void Detach_Click(object sender, RoutedEventArgs e) { if (Tabs.SelectedItem is TabItem ti) DetachTab(ti); }
    private void Merge_Click(object sender, RoutedEventArgs e) { if (Tabs.SelectedItem is TabItem ti) MergeTab(ti); }
    private void CloseTab_Click(object sender, RoutedEventArgs e) => CloseActiveTab();
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void Copy_Click(object sender, RoutedEventArgs e) => ActiveDoc?.Copy();
    private void Paste_Click(object sender, RoutedEventArgs e) => ActiveDoc?.Paste();
    private void ClearScreen_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ClearScreen();
    private void ClearBuffer_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ClearBuffer();
    private void ScrollEnd_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ScrollEnd();
    private void SaveLog_Click(object sender, RoutedEventArgs e) => ActiveDoc?.SaveVisibleLog();

    // ── 연속 로깅 ────────────────────────────────────────────────────────────────

    /// <summary>메뉴를 열 때마다 활성 탭의 로깅 상태로 문구를 맞춘다(탭 전환·실패 자동정지 대응).</summary>
    private void TerminalMenu_Opened(object sender, RoutedEventArgs e)
        => MenuLogToggle.Header = Loc.S(ActiveDoc?.IsLogging == true ? "Menu.LogStop" : "Menu.LogStart");

    private void LogToggle_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ToggleLogging();
    private void Find_Click(object sender, RoutedEventArgs e) => ActiveDoc?.ShowFind();

    private void DiagCapture_Click(object sender, RoutedEventArgs e)
    {
        bool on = MenuDiagCapture.IsChecked;
        DiagLog.Capture = on;
        _state.DiagCapture = on;
        _state.Save();
        DiagLog.Info($"진단 캡처 {(on ? "켜짐" : "꺼짐")}");
        // 전역 설정 — 열린 모든 창의 메뉴 체크 동기화(AutoReconnect 와 같은 방침).
        foreach (var w in Application.Current.Windows.OfType<ShellWindow>())
            w.MenuDiagCapture.IsChecked = on;
    }
    private void FontLarger_Click(object sender, RoutedEventArgs e) => ActiveDoc?.AdjustFont(+1);
    private void FontSmaller_Click(object sender, RoutedEventArgs e) => ActiveDoc?.AdjustFont(-1);

    private void SyncLanguageChrome()
    {
        MenuLangKo.IsChecked = Loc.Language == AppLanguage.Korean;
        MenuLangEn.IsChecked = Loc.Language == AppLanguage.English;
    }

    /// <summary>
    /// 언어 전환. 재시작하면 시리얼 연결과 MCP 서버가 끊기므로, 문자열을 인덱서 바인딩으로 두고
    /// 알림 한 번으로 화면을 갈아끼운다(연결 유지). 코드에서 만든 문자열은 Loc.Changed 를 받는 쪽이 다시 만든다.
    /// </summary>
    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !Enum.TryParse<AppLanguage>(tag, out var lang))
            return;

        Loc.SetLanguage(lang);   // 각 창이 Loc.Changed 를 구독해 스스로 갱신한다
        _state.Language = lang;
        _state.Save();

        foreach (var w in Application.Current.Windows.OfType<ShellWindow>())
            w.SyncLanguageChrome();  // 메뉴 체크 표시(라디오)는 상태 동기화라 별도
    }

    /// <summary>
    /// 언어 전환 알림. XAML 바인딩은 스스로 갱신되지만 <b>코드가 조립해 보관한</b> 문자열
    /// (탭 제목·상태바·메트릭·칩 툴팁)은 다시 만들어야 한다.
    /// 이 구독이 빠져 있어서 <c>Loc.Changed</c> 는 발생만 하고 받는 곳이 하나도 없었다.
    /// </summary>
    private void OnLanguageChanged()
    {
        foreach (var d in AllDocs()) d.RefreshLocalizedText();
        RefreshChrome();
    }

    private void Timestamps_Click(object sender, RoutedEventArgs e)
    {
        bool on = MenuTimestamps.IsChecked;
        _state.ShowTimestamps = on;
        _state.Save();
        // 전역 설정 — 모든 창/탭과 메뉴 체크 동기화(명령 바/자동 재연결과 같은 방침).
        foreach (var w in Application.Current.Windows.OfType<ShellWindow>())
        {
            w.MenuTimestamps.IsChecked = on;
            foreach (var d in w.AllDocs()) d.SetTimestamps(on);
        }
    }

    /// <summary>툴바 아이콘/메뉴의 IsChecked 를 현재 레이아웃과 동기화(라디오 동작).</summary>
    private void SyncSplitChrome()
    {
        BtnSplitSingle.IsChecked = _split == SplitLayout.Single;
        BtnSplitV.IsChecked = _split == SplitLayout.Columns;
        BtnSplitH.IsChecked = _split == SplitLayout.Rows;
        BtnSplitGrid.IsChecked = _split == SplitLayout.Grid;
        MenuSplitSingle.IsChecked = _split == SplitLayout.Single;
        MenuSplitV.IsChecked = _split == SplitLayout.Columns;
        MenuSplitH.IsChecked = _split == SplitLayout.Rows;
        MenuSplitGrid.IsChecked = _split == SplitLayout.Grid;
    }

    private void SetSplitLayout(SplitLayout layout)
    {
        _split = layout;
        RenderContent();
        RefreshChrome();
        ActiveDoc?.FocusTerminal();
    }

    private void SplitSingle_Click(object sender, RoutedEventArgs e) => SetSplitLayout(SplitLayout.Single);
    private void SplitV_Click(object sender, RoutedEventArgs e) => SetSplitLayout(SplitLayout.Columns);
    private void SplitH_Click(object sender, RoutedEventArgs e) => SetSplitLayout(SplitLayout.Rows);
    private void SplitGrid_Click(object sender, RoutedEventArgs e) => SetSplitLayout(SplitLayout.Grid);

    // ── 저장 명령 ────────────────────────────────────────────────────────────────

    private void CommandBar_Click(object sender, RoutedEventArgs e) => SetCommandBar(MenuCommandBar.IsChecked);

    private void ToggleCommandBar() => SetCommandBar(!_state.ShowCommandBar);

    /// <summary>칩 바 표시 여부는 전역 설정 — 열린 모든 창/탭과 메뉴 체크를 함께 동기화한다(AutoReconnect 와 같은 방침).</summary>
    private void SetCommandBar(bool show)
    {
        _state.ShowCommandBar = show;
        _state.Save();
        foreach (var w in Application.Current.Windows.OfType<ShellWindow>())
        {
            w.MenuCommandBar.IsChecked = show;
            foreach (var d in w.AllDocs()) d.SetCommandBarVisible(show);
        }
    }

    private void SaveCommand_Click(object sender, RoutedEventArgs e) => ActiveDoc?.SaveCurrentInputAsCommand();

    private void EditCommands_Click(object sender, RoutedEventArgs e)
        => CommandEditDialog.ShowEditor(_commands, this, _sessions, ActiveDoc?.CurrentCommandGroup);

    private void McpEnabled_Click(object sender, RoutedEventArgs e)
    { ActiveDoc?.McpSetEnabled(MenuMcpEnabled.IsChecked); RefreshMcpChrome(); }
    private void McpReadOnly_Click(object sender, RoutedEventArgs e)
    { ActiveDoc?.McpSetReadOnly(MenuMcpReadOnly.IsChecked); RefreshMcpChrome(); }
    private void McpCopyHttpCmd_Click(object sender, RoutedEventArgs e) => ActiveDoc?.McpCopyHttpCommand();

    // 안내는 탭이 없어도(포트를 아직 안 열었어도) 볼 수 있어야 한다 — ActiveDoc 을 요구하지 않는다.
    private void McpGuide_Click(object sender, RoutedEventArgs e) => new McpGuideDialog(this).ShowDialog();

    private void ParsePanel_Click(object sender, RoutedEventArgs e)
    {
        ActiveDoc?.ToggleParsePanel();
        RefreshMcpChrome();   // 탭이 없을 때 눌러도 체크가 허상으로 남지 않게
    }

    private void About_Click(object sender, RoutedEventArgs e)
        => new AboutDialog { Owner = this }.ShowDialog();

    // ── 탭 순서 변경(드래그) ─────────────────────────────────────────────────────

    private Point _dragStart;
    private TabItem? _dragTab;

    private void Tabs_DragDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null) return;
        var ti = FindAncestor<TabItem>(e.OriginalSource as DependencyObject);
        if (ti is not null && Tabs.Items.Contains(ti))
        {
            _dragTab = ti;
            _dragStart = e.GetPosition(Tabs);
        }
    }

    private void Tabs_DragMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is null || e.LeftButton != MouseButtonState.Pressed) return;
        if (!Tabs.Items.Contains(_dragTab)) { _dragTab = null; return; }

        var pos = e.GetPosition(Tabs);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance) return;

        var over = FindAncestor<TabItem>(e.OriginalSource as DependencyObject);
        if (over is null || ReferenceEquals(over, _dragTab) || !Tabs.Items.Contains(over)) return;

        int to = Tabs.Items.IndexOf(over);
        Tabs.Items.Remove(_dragTab);
        Tabs.Items.Insert(to, _dragTab);
        Tabs.SelectedItem = _dragTab;
        if (IsSplit) RenderContent();
    }

    private void Tabs_DragUp(object sender, MouseButtonEventArgs e) => _dragTab = null;

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    // ── 창 위치/크기 ─────────────────────────────────────────────────────────────

    private void RestoreWindowBounds()
    {
        if (_state.WindowWidth is > 0 && _state.WindowHeight is > 0)
        {
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
            double w = Math.Min(_state.WindowWidth!.Value, vw);
            double h = Math.Min(_state.WindowHeight!.Value, vh);
            double left = _state.WindowLeft ?? Left, top = _state.WindowTop ?? Top;
            left = Math.Max(vl, Math.Min(left, vl + vw - w));
            top = Math.Max(vt, Math.Min(top, vt + vh - h));
            Width = w; Height = h; Left = left; Top = top;
        }
    }

    private void CascadeFromPrimary()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        var baseWin = Primary ?? this;
        Left = baseWin.Left + 36;
        Top = baseWin.Top + 36;
        Width = baseWin.Width;
        Height = baseWin.Height;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        Loc.Changed -= OnLanguageChanged;   // 생성자의 += 와 짝(정적 이벤트 → 창을 붙잡는다)
        Mcp.McpHost.StateChanged -= RefreshMcpChrome;   // 같은 이유(정적 이벤트)

        foreach (var ti in Tabs.Items.OfType<TabItem>().ToList())
        {
            DetachTabHooks(ti);
            DocOf(ti)?.CloseDocument();
        }

        if (_isPrimary)
        {
            try
            {
                if (WindowState == WindowState.Normal)
                {
                    _state.WindowLeft = Left;
                    _state.WindowTop = Top;
                    _state.WindowWidth = Width;
                    _state.WindowHeight = Height;
                }
                _state.Save();
            }
            catch (Exception ex) { DiagLog.Warn($"종료 저장 실패: {ex.Message}"); }
        }
    }
}
