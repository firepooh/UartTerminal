using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using UartTerminal.Core.Config;
using UartTerminal.Core.Serial;
using UartTerminal.Core.Terminal;
using UartTerminal.Mcp;
using UartTerminal.Rendering;

namespace UartTerminal;

/// <summary>
/// 하나의 UART 세션을 담는 자족 단위(Tier A 탭 문서). 시리얼 세션·터미널 엔진·렌더러·MCP·입력창을
/// 모두 이 UserControl 이 소유하므로, 탭을 다른 창으로 옮겨도(같은 프로세스 내 reparent) 연결이 유지된다.
/// 창(ShellWindow)은 메뉴/상태바를 이 컨트롤의 메서드/이벤트에 연결한다.
/// </summary>
public partial class UartDocumentView : UserControl
{
    private readonly AppState _state;
    private readonly CommandStore _commands;
    private readonly SessionStore _sessions;
    private readonly Core.Parsing.ParserStore _parsers;

    // 연결 시 선택된 통신 속도를 담는다(readonly 아님). 수동 재연결·자동 재연결(TryOpenSessionCore)·
    // MCP uart_open 이 모두 이 필드를 쓰므로, 여기만 갱신하면 세 경로가 같은 속도로 일관되게 열린다.
    private SerialConnectionParams _params = SerialConnectionParams.Default;

    // '열 때 보드 리셋'·'개행 규약'도 속도와 같은 성격의 접속 속성(장치마다 다르다) → 탭이 소유하고
    // 세션에 저장된다. _state 의 같은 이름 값들은 '마지막으로 쓴 값'(새 탭 기본값)일 뿐이다.
    // 속도만은 포트별로 기억한다(_state.PortBauds) — 보드마다 속도가 달라 전역 값 하나로는 어긋난다.
    private bool _resetOnOpen;
    private ReceiveNewline _nlRx = ReceiveNewline.CrLf;
    private TransmitNewline _nlTx = TransmitNewline.Cr;

    private readonly Encoding _txEncoding = new UTF8Encoding(false);

    private TerminalEngine? _engine;
    private TerminalView? _view;
    private ConnectionController? _conn; // 연결 수명주기 상태머신(UI 비의존) — 세션/재연결/양보 관리
    private UartBridge? _bridge;
    /// <summary>탭이 닫혔다. 진행 중인 여러 줄 전송이 이걸 보고 멈춘다.</summary>
    private bool _closed;

    /// <summary>
    /// HTTP 레지스트리에 지금 등록돼 있는 포트명(없으면 null). <see cref="_portName"/> 을 그대로 쓰지 않는 이유는
    /// 포트가 바뀔 때 <see cref="_portName"/> 이 <b>먼저</b> 갱신되기 때문이다 — 그러면 예전 이름을 못 지운다.
    /// </summary>
    private string? _exposedPort;
    private string _portName = "";

    // 자동 재연결 폴링 타이머: 대기 '상태'는 컨트롤러가 소유하고, 실제 DispatcherTimer 는 호스트가 돌린다.
    private DispatcherTimer? _reconnectTimer;
    // 연결 감시 타이머: 연결 중 포트가 사라지면(유휴 케이블 뽑기) 감지해 컨트롤러에 알린다.
    private DispatcherTimer? _watchdogTimer;

    private readonly List<string> _history = new();
    private int _historyIndex;

    // 셸(창)이 상태바/제목/MCP 체크를 갱신하도록 알림
    public event Action? TitleChanged;
    public event Action<string>? StatusChanged;
    public event Action<string>? MetricsChanged;
    public event Action? McpStateChanged;

    public string PortName => _portName;
    public bool IsConnected => _conn?.IsConnected ?? false;
    public bool IsReconnecting => _conn?.IsReconnecting ?? false;
    public bool IsPortReleased => _conn?.IsPortReleased ?? false;
    public bool McpEnabled => _bridge?.Enabled ?? false;
    public bool McpReadOnly => _bridge?.ReadOnly ?? false;
    public string StatusMessage { get; private set; } = "";

    /// <summary>지금 상태 메시지가 가리키는 파일(로그 시작/정지). 있으면 상태바가 클릭 가능해진다.</summary>
    public string? StatusLinkPath { get; private set; }
    public string MetricsMessage { get; private set; } = "";

    /// <summary>탭 헤더용 제목(포트 + 연결 상태).</summary>
    public string Title
    {
        get
        {
            if (string.IsNullOrEmpty(_portName)) return Loc.S("Doc.TitleNew");
            if (_conn is null) return Loc.F("Doc.TitleDisconnected", _portName);
            if (_conn.IsConnected) return _portName;
            if (_conn.IsPortReleased) return Loc.F("Doc.TitleReleased", _portName);
            if (_conn.IsReconnecting) return Loc.F("Doc.TitleReconnecting", _portName);
            return Loc.F("Doc.TitleDisconnected", _portName);
        }
    }

    /// <summary>
    /// 탭·분할 패널에 쓰는 짧은 이름(포트만). 연결 상태는 옆의 점(●)이 이미 말하고 있어
    /// "[끊김]" 까지 붙이면 같은 말을 두 번 하면서 탭 폭만 들쭉날쭉해진다.
    /// 창 제목(<see cref="Title"/>)에는 상태를 남긴다 — 작업 표시줄에는 점이 없다.
    /// </summary>
    public string TabLabel => string.IsNullOrEmpty(_portName) ? Loc.S("Doc.TitleNew") : _portName;

    public UartDocumentView(AppState state, CommandStore commands, SessionStore sessions,
                            Core.Parsing.ParserStore parsers)
    {
        InitializeComponent();
        _state = state;
        _commands = commands;
        _sessions = sessions;
        _parsers = parsers;
        // 마지막으로 쓴 값을 새 탭의 기본값으로(세션 없이 열 때 이 값이 그대로 쓰인다)
        _resetOnOpen = state.ResetOnOpen;
        _nlRx = state.NewlineRx;
        _nlTx = state.NewlineTx;
        // 속도는 포트가 정해져야 고를 수 있다(포트별 기억). 열기 전까지는 기본값으로 둔다.
        _params = MakeParams(Core.Serial.BaudRates.Default);
        _commands.Changed += OnCommandsChanged;
        SetCommandBarVisible(state.ShowCommandBar);
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewTextInput += OnPreviewTextInput;
    }

    private Window? OwnerWindow => Window.GetWindow(this);

    /// <summary>
    /// 통신 속도 + '열 때 보드 리셋' 만 반영한 접속 파라미터. 나머지는 고정(README §2) —
    /// 오픈 시 DTR/RTS deassert 는 ESP32 의 의도치 않은 리셋/부트모드 진입을 막는 안전장치(R2)다.
    /// 리셋을 <b>원할 때</b>만 오픈 직후 EN 펄스를 주도록 ResetOnOpen 으로 분리했다.
    /// 범위를 벗어난 값(손편집된 state.json 등)은 기본값으로 되돌린다.
    /// </summary>
    private SerialConnectionParams MakeParams(int baud)
    {
        int b = baud is >= 300 and <= 4_000_000 ? baud : PortSelectDialog.DefaultBaud;
        return new SerialConnectionParams { BaudRate = b, ResetOnOpen = _resetOnOpen };
    }

    // ── 연결 수명주기 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 최초 연결(엔진/뷰/브리지/MCP 서버 생성 후 세션 오픈).
    /// resetOnOpen 은 이 연결의 속성이고, 개행은 <b>null 이면 지정 없음</b> → 현재(기본) 값을 유지한다.
    /// </summary>
    public void ConnectTo(PortInfo port, int baud, bool resetOnOpen = false,
                          ReceiveNewline? newlineRx = null, TransmitNewline? newlineTx = null)
    {
        _portName = port.PortName;
        _resetOnOpen = resetOnOpen;
        if (newlineRx is { } rx) _nlRx = rx;
        if (newlineTx is { } tx) _nlTx = tx;
        _params = MakeParams(baud);
        EnsureEngine();
        OpenSession();
        SaveConnectionDefaults();
    }

    /// <summary>다음 새 탭/다이얼로그의 기본값으로 쓰일 '마지막으로 쓴 접속 값'을 기록.</summary>
    private void SaveConnectionDefaults()
    {
        _state.LastPort = _portName;
        _state.RememberBaud(_portName, _params.BaudRate);   // 포트별로 기억 — 다른 포트의 기본값이 되지 않게
        _state.ResetOnOpen = _resetOnOpen;
        _state.NewlineRx = _nlRx;
        _state.NewlineTx = _nlTx;
        _state.Save();
    }

    /// <summary>포트 리스트를 다시 보여주고 선택 포트로 재연결. 선택 확정 시에만 기존 세션을 닫는다.</summary>
    public void ReconnectViaDialog()
    {
        string? preselect = string.IsNullOrEmpty(_portName) ? _state.LastPort : _portName;
        // 세션 목록을 함께 띄운다. 전에는 sessions:null 이라 '포트만 다시 고르는' 화면이었는데,
        // 그러면 이미 포트를 열어 둔 탭에 저장해 둔 프로필을 적용할 방법이 앱 어디에도 없었다
        // (새 탭은 같은 포트를 두 번 열 수 없어 막힌다).
        // MCP 체크: 처음 여는 탭은 기본(켜짐), 이미 쓰던 탭은 지금 상태를 그대로 보여 준다.
        // 속도도 같다: 쓰던 탭은 지금 속도, 처음 여는 탭은 그 포트의 기억(없으면 115200).
        int baud = _engine is null ? _state.BaudFor(preselect) : _params.BaudRate;
        var dlg = new PortSelectDialog(preselect, baud, sessions: _sessions,
                                       preselectResetOnOpen: _resetOnOpen,
                                       preselectMcpOnOpen: _engine is null || McpEnabled,
                                       baudForPort: _state.BaudFor) { Owner = OwnerWindow };
        if (dlg.ShowDialog() != true || dlg.SelectedPort is not { } port)
        {
            // 취소는 아무것도 바꾸지 않아야 한다. 특히 진행 중인 자동 재연결 대기를 죽이면
            // USB 를 다시 꽂아도 되살아나지 않는다(사용자가 직접 재연결해야 함).
            SetStatus((_conn?.IsReconnecting ?? false)
                ? Loc.F("Conn.ReconnectCanceledWaiting", _portName)
                : Loc.S("Conn.ReconnectCanceled"));
            return;
        }

        CloseCurrentSession(); // OpenSession→OpenUserInitiated 이 자동 재연결 대기를 종료한다

        if (_engine is null)
        {
            ConnectTo(port, dlg.SelectedBaud, dlg.SelectedResetOnOpen,
                      dlg.SelectedNewlineRx, dlg.SelectedNewlineTx);
            ApplySession(dlg.SelectedSessionName, dlg.SelectedCommandGroup,
                         dlg.SelectedLogFolder, dlg.SelectedMcpOnOpen);
            return;
        }

        if (!string.Equals(port.PortName, _portName, StringComparison.OrdinalIgnoreCase))
        {
            _portName = port.PortName;
            RepointMcpExposure();
            RaiseTitle();
        }
        // 속도/리셋 변경은 세션을 새로 여는 것으로 반영된다(위에서 기존 세션을 닫았고 아래에서 재오픈).
        _resetOnOpen = dlg.SelectedResetOnOpen;
        // 개행은 세션으로 접속한 경우에만 값이 오고, 아니면 이 탭의 값을 유지한다.
        if (dlg.SelectedNewlineRx is { } rx) SetReceiveNewline(rx);
        if (dlg.SelectedNewlineTx is { } tx) SetTransmitNewline(tx);
        _params = MakeParams(dlg.SelectedBaud);

        OpenSession();
        SaveConnectionDefaults();
        RefreshMetrics();
        // 연결 뒤에 적용 — 안내가 "연결됨" 에 덮이지 않게(새 탭과 같은 순서).
        // 전에는 SetCommandGroup 만 불러서 세션 이름·로그 폴더·열 때 MCP 가 조용히 빠졌다.
        ApplySession(dlg.SelectedSessionName, dlg.SelectedCommandGroup,
                     dlg.SelectedLogFolder, dlg.SelectedMcpOnOpen);
    }

    /// <summary>
    /// 저장된 프로필을 <b>지금 이 탭에</b> 적용한다(세션 관리에서 더블클릭).
    /// 포트를 이미 쥐고 있어도 되게 기존 세션을 먼저 닫고 다시 연다 —
    /// 새 탭으로는 같은 포트를 두 번 열 수 없어 이 경로가 필요하다.
    /// </summary>
    public void ApplySessionProfile(SessionProfile s)
    {
        CloseCurrentSession();

        if (!string.IsNullOrWhiteSpace(s.Port) &&
            !string.Equals(s.Port, _portName, StringComparison.OrdinalIgnoreCase))
        {
            _portName = s.Port;
            RepointMcpExposure();
            RaiseTitle();
        }

        _resetOnOpen = s.ResetOnOpen;
        if (s.NewlineRx is { } rx) SetReceiveNewline(rx);
        if (s.NewlineTx is { } tx) SetTransmitNewline(tx);
        _params = MakeParams(s.Baud);

        if (_engine is null) EnsureEngine();
        OpenSession();
        SaveConnectionDefaults();
        RefreshMetrics();

        ApplySession(s.Name, s.CommandGroup, s.LogFolder, s.McpOnOpen);
    }

    public void Disconnect() => _conn?.Disconnect();

    /// <summary>
    /// 탭 머리의 상태 점을 눌렀을 때: 연결돼 있으면 끊고, 끊겨 있으면 <b>같은 포트·같은 설정으로</b>
    /// 다시 연다(포트 선택 다이얼로그를 띄우지 않는다 — 그러면 '토글' 이 아니라 '재연결 마법사'다).
    ///
    /// 로깅 중 끊기는 되돌릴 수 없는 손실이라(그 시점부터의 수신이 파일에 안 남는다) 그때만 확인을 받는다.
    /// 재연결 대기/AI 양보 상태도 '연결 쪽' 으로 본다 — 그 상태에서 점을 누르는 의도는 '멈춰라' 다.
    /// </summary>
    public void ToggleConnection()
    {
        if (_conn is null || string.IsNullOrEmpty(_portName)) return;

        bool live = _conn.IsConnected || _conn.IsReconnecting || _conn.IsPortReleased;
        if (live)
        {
            if (IsLogging)
            {
                var r = MessageBox.Show(OwnerWindow, Loc.F("Doc.DisconnectWhileLogging", _portName),
                    "UartTerminal", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (r != MessageBoxResult.OK) return;
            }
            _conn.Disconnect();
            SetStatus(Loc.F("Doc.DisconnectedByUser", _portName));
            return;
        }

        // 열려 있던 세션이 남아 있을 수 있으니 정리하고 연다(OpenSession 이 상태/실패 안내를 담당).
        CloseCurrentSession();
        OpenSession();
        RefreshMetrics();
    }

    private void EnsureEngine()
    {
        if (_engine is not null) return;

        _engine = new TerminalEngine(new UTF8Encoding(false), maxLines: 10_000)
        {
            ReceiveNewline = _nlRx,
        };
        _bridge = new UartBridge(_engine) { TransmitNewline = _nlTx };

        // 연결 수명주기(세션/재연결/양보/지연콜백 무력화)는 UI 비의존 컨트롤러가 소유.
        // 호스트는 세션 생성 팩토리·UI 마샬링(post)·상태 알림(notify)·상태바만 배선한다.
        _conn = new ConnectionController(
            _engine, _bridge,
            // 파라미터를 열 때마다 새로 만든다 — '열 때 보드 리셋' 같은 전역 설정을 다른 창에서 바꿔도
            // 이 탭의 자동 재연결/MCP 재오픈까지 즉시 반영된다(캐시된 _params 로 인한 불일치 방지).
            factory: () => new SerialPortSession(_portName, MakeParams(_params.BaudRate)),
            portName: () => _portName,
            post: a => Dispatcher.BeginInvoke(a),
            autoReconnect: () => _state.AutoReconnect,
            notify: OnConnStateChanged,
            status: SetStatus);

        _engine.Respond = mem => // DSR 등 응답 → TX
        {
            if (DiagLog.Capture) DiagLog.Trace($"TX(resp)[{mem.Length}] {DiagLog.Escape(mem.Span)}");
            _conn.Enqueue(mem);
        };

        // 연속 로깅 tee: 로거가 없으면 null 체크 한 번이 전부라 상시 걸어 둔다.
        // 컨트롤러에 걸려 있어 재연결로 세션이 바뀌어도 로깅이 이어진다.
        _conn.RxTee = data => _logger?.Append(data.Span);                      // 원시 모드
        _conn.AfterReceive = () =>                                             // RX 워커 스레드
        {
            _logger?.AppendRenderedLines(_engine.Buffer);                      // 화면 모드 로깅
            QueueParseScan();                                                  // 파싱 패널(있으면)
        };

        // uart_close/uart_open 은 MCP 서버 스레드에서 호출되므로 UI 스레드로 마샬링해 포트를 닫고/연다.
        _bridge.SetPortController(
            () => Dispatcher.InvokeAsync(_conn.McpRelease).Task,
            () => Dispatcher.InvokeAsync(_conn.McpReopen).Task);
        RaiseMcpState();

        // 옛 state.json(값 없음 → 0 아님, 기본 1.0)과 손으로 고친 이상값을 한 번에 흡수한다.
        _parseFontScale = Math.Clamp(_state.ParseFontScale, ParseScaleMin, ParseScaleMax);

        _view = new TerminalView(_engine.Buffer) { FontSize = _state.FontSize, ShowTimestamps = _state.ShowTimestamps };
        _view.ScrollMetricsChanged += OnScrollMetrics;
        _view.AutoCopyRequested += TrySetClipboard;
        _view.AutoCopyRequested += MaybePinParse;   // 선택 텍스트에 정의된 메시지가 있으면 패널을 그 메시지로 고정
        _view.PasteRequested += DoPaste;
        ViewHost.Child = _view;
    }

    /// <summary>사용자 개시 연결(성공 시 포커스, 실패 시 팝업). 실제 상태 전이는 컨트롤러가 담당.</summary>
    private void OpenSession()
    {
        switch (_conn!.OpenUserInitiated())
        {
            case OpenOutcome.Success:
                SetStatus(Loc.F("Conn.Connected", _portName));
                _view?.Focus();
                break;
            case OpenOutcome.InUse:
                SetStatus(Loc.F("Conn.InUse", _portName));
                MessageBox.Show(OwnerWindow, Loc.F("Conn.InUseBody", _portName),
                    "UartTerminal", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
            default:
                SetStatus(Loc.F("Conn.OpenFailed", _conn.LastOpenError));
                MessageBox.Show(OwnerWindow, Loc.F("Conn.OpenFailedBody", _portName, _conn.LastOpenError),
                    "UartTerminal", MessageBoxButton.OK, MessageBoxImage.Error);
                break;
        }
    }

    // ── 자동 재연결 폴링 타이머(대기 '상태'는 컨트롤러, 실제 타이머는 호스트) ──────
    // 컨트롤러가 IsReconnecting 을 켜면(장치 분리) 1.5초 주기로 tick 하며 포트 존재를 확인해 재오픈 시도.

    /// <summary>컨트롤러 상태 변경 알림 → 재연결/감시 타이머 동기화 + 제목/메트릭 갱신.</summary>
    private void OnConnStateChanged()
    {
        // 재연결 대기: 포트가 다시 나타나는지 폴링
        if (_conn is { IsReconnecting: true })
        {
            if (_reconnectTimer is null)
            {
                _reconnectTimer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(1500) };
                _reconnectTimer.Tick += (_, _) => _conn?.ReconnectTick(PortEnumerator.PortExists(_portName));
            }
            if (!_reconnectTimer.IsEnabled) _reconnectTimer.Start();
        }
        else
        {
            _reconnectTimer?.Stop();
        }

        // 연결 감시: 연결 중 포트가 목록에서 사라지면(유휴 케이블 뽑기) DeviceRemoved 로 취급
        if (_conn is { IsConnected: true })
        {
            if (_watchdogTimer is null)
            {
                _watchdogTimer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(1500) };
                _watchdogTimer.Tick += (_, _) =>
                {
                    if (_conn is { IsConnected: true } && !PortEnumerator.PortExists(_portName))
                        _conn.HandlePortVanished();
                };
            }
            if (!_watchdogTimer.IsEnabled) _watchdogTimer.Start();
        }
        else
        {
            _watchdogTimer?.Stop();
        }

        RaiseTitle();
        RefreshMetrics();
    }

    /// <summary>설정에서 자동 재연결을 끌 때 진행 중인 대기를 취소.</summary>
    public void CancelAutoReconnect() => _conn?.CancelAutoReconnect();

    private void CloseCurrentSession() => _conn?.CloseCurrentSession();

    /// <summary>
    /// 포트가 바뀌면 노출을 새 이름으로 옮긴다. <b>사용자가 할 일은 없다</b> —
    /// 등록 URL 에 포트명이 없어서 재등록이 필요 없다(파이프 시절에는 파이프 이름이 바뀌어
    /// 상태 표시줄로 재등록을 안내해야 했다). 툴 호출의 port 인자만 새 이름을 쓰면 된다.
    /// </summary>
    private void RepointMcpExposure()
    {
        if (_bridge is null) return;
        HideFromHttp();                       // 옛 포트명으로 남은 등록을 먼저 거둔다
        if (_bridge.Enabled) ExposeToHttp();
        RaiseMcpState();
    }

    // ── 입력 / TX ─────────────────────────────────────────────────────────────

    private void OnPreviewTextInput(object? sender, TextCompositionEventArgs e)
    {
        if (!IsConnected || string.IsNullOrEmpty(e.Text)) return;
        if (_view is null || !_view.IsKeyboardFocusWithin) return; // 메인 뷰 포커스일 때만 type-through
        Send(_txEncoding.GetBytes(e.Text));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;

        // 창-레벨 단축키/타입-스루는 메인 터미널 뷰가 포커스일 때만(입력창/메뉴 포커스 시 그쪽에 위임)
        if (_view is null || !_view.IsKeyboardFocusWithin) return;

        if (mods == ModifierKeys.Control && e.Key == Key.Insert)
        { Copy(); e.Handled = true; return; }
        if (mods == ModifierKeys.Shift && e.Key == Key.Insert)
        { DoPaste(); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && e.Key == Key.End)
        { _view.ScrollToEnd(); e.Handled = true; return; }
        if (e.Key == Key.PageUp)
        { _view.ScrollByRows(-(_view.Rows - 1)); e.Handled = true; return; }
        if (e.Key == Key.PageDown)
        { _view.ScrollByRows(_view.Rows - 1); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && (e.Key == Key.OemPlus || e.Key == Key.Add))
        { AdjustFont(+1); e.Handled = true; return; }
        if (mods == ModifierKeys.Control && (e.Key == Key.OemMinus || e.Key == Key.Subtract))
        { AdjustFont(-1); e.Handled = true; return; }

        if (!IsConnected) return;

        var bytes = KeyMap.Map(e.Key, mods, _nlTx);
        if (bytes is not null)
        {
            Send(bytes);
            e.Handled = true;
        }
    }

    private void Send(byte[] data)
    {
        if (DiagLog.Capture) DiagLog.Trace($"TX[{data.Length}] {DiagLog.Escape(data)}");
        _conn?.Enqueue(data);
        _view?.ScrollToEnd();
    }

    // ── 하단 입력 전용 창 ───────────────────────────────────────────────────────

    // 입력 필드 테두리 강조는 CommandInput 스타일(포커스 시 accent)이 처리. 프롬프트만 밝게.
    private void InputBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
        => Prompt.Foreground = Theme.Brush("PromptActive");

    private void InputBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        => Prompt.Foreground = Theme.Brush("PromptIdle");

    private void Send_Click(object sender, RoutedEventArgs e) => SendInputLine();

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: SendInputLine(); e.Handled = true; break;
            case Key.Up: HistoryNav(-1); e.Handled = true; break;
            case Key.Down: HistoryNav(+1); e.Handled = true; break;
            case Key.Escape: InputBox.Clear(); _historyIndex = _history.Count; e.Handled = true; break;
        }
    }

    private void SendInputLine()
    {
        if (!IsConnected) { SetStatus(Loc.S("Doc.NotConnectedInput")); return; }
        SendLine(InputBox.Text);
        InputBox.Clear();
    }

    /// <summary>한 줄 전송 + 히스토리 적재. 입력창 전송과 칩 전송이 같은 경로를 쓰도록 분리(개행은 송신 설정값).</summary>
    private void SendLine(string line)
    {
        Send(_txEncoding.GetBytes(line + _nlTx.Text()));
        if (!string.IsNullOrEmpty(line))
        {
            _history.Add(line);
            if (_history.Count > 200) _history.RemoveAt(0);
        }
        _historyIndex = _history.Count;
    }

    private void HistoryNav(int dir)
    {
        if (_history.Count == 0) return;
        int next = Math.Clamp(_historyIndex + dir, 0, _history.Count);
        if (next == _historyIndex) return;
        _historyIndex = next;
        InputBox.Text = _historyIndex < _history.Count ? _history[_historyIndex] : "";
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    // ── 저장 명령 칩 바 ─────────────────────────────────────────────────────────
    // "버튼 = 한 줄 문자열 전송"까지만. 다단계 시퀀스/대기/조건은 MCP(uart_send/uart_expect)의 영역이다.

    /// <summary>이 탭이 쓰는 명령 그룹 이름(탭별 독립). 세션 접속 시 자동 설정된다.</summary>
    private string? _commandGroup;

    private void OnCommandsChanged() { SyncGroupSelector(); RebuildCommandChips(); }

    /// <summary>칩 바 표시/숨김(전역 설정, Alt+B). 숨기면 세로 픽셀을 전혀 쓰지 않는다.</summary>
    /// <summary>사용자가 명령 바를 켜 두었는가(Alt+B). 명령이 없어 '감춘' 것과 구분한다.</summary>
    private bool _commandBarEnabled = true;

    public void SetCommandBarVisible(bool show)
    {
        _commandBarEnabled = show;
        CommandBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { SyncGroupSelector(); RebuildCommandChips(); }
    }

    /// <summary>
    /// 세션이 지정한 명령 그룹으로 전환.
    ///
    /// 그룹이 <b>지금은 없는 이름</b>이면(그룹을 지웠거나 이름을 바꿨는데 sessions.json 은 옛 이름을
    /// 그대로 갖고 있는 경우) 첫 그룹으로 떨어진다. 예전에는 이걸 조용히 넘겨서,
    /// 세션마다 다른 그룹을 지정해 뒀는데도 <b>모든 탭이 첫 그룹을 보여주는</b> 상태가 되고
    /// 사용자는 이유를 알 수 없었다. 이제 상태바로 알린다.
    /// </summary>
    public void SetCommandGroup(string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return;

        if (_commands.FindGroup(groupName) is null)
        {
            string used = CurrentCommandGroup ?? "";
            SetStatus(Loc.F("Doc.CommandGroupMissing", groupName, used));
            DiagLog.Warn($"세션의 명령 그룹 없음: '{groupName}' → '{used}' 사용");
            return;
        }

        _commandGroup = groupName;
        SyncGroupSelector();
        RebuildCommandChips();
        RefreshMetrics();
    }

    // ── 메시지 파싱 패널 ─────────────────────────────────────────────────────────
    // 장비→서버 보고 라인("T5=v_v_v&…" 류)을 parsers.json 의 필드 정의로 해석해 오른쪽에 보여준다.
    // 엔진(Core.Parsing)은 프로토콜을 모른다 — 어떤 키·필드가 있는지는 전부 사용자 정의 파일이 정한다.
    //
    // 패널은 '마지막 라인' 이 아니라 <b>키별 최신 상태</b>를 누적해 보여준다: T5 가 갱신돼도
    // 그 전에 온 T11·T16 은 그대로 남는다(장비 상태 대시보드). 키마다 수신 횟수를 세고,
    // 섹션 제목 클릭으로 접고 펼친다(기본값은 정의 파일의 collapsed).

    private bool _parsePinned;              // 선택으로 고정됨(최신 따라가기 중지)
    private long _parseNextAbs = -1;        // 다음에 살필 절대 라인 번호(로거와 같은 방식)
    private string? _parseCarryLine;        // 지난 스캔의 마지막 완성 줄(afterLine 이 스캔 경계를 넘게)
    private int _parseScanQueued;           // RX 스레드 → UI 디스패치 병합(0/1)
    private double _parsePanelWidth = 320;  // 마지막으로 쓴 패널 폭(스플리터 조절값을 토글 간에 유지)

    /// <summary>키 → 마지막으로 수신한 블록(누적 상태). 새 수신은 그 키만 덮어쓴다.</summary>
    private readonly Dictionary<string, Core.Parsing.ParsedBlock> _parseBlocks = new(StringComparer.Ordinal);

    /// <summary>키 → 수신 횟수(패널이 본 것 기준 — 지우기로 리셋).</summary>
    private readonly Dictionary<string, int> _parseCounts = new(StringComparer.Ordinal);

    /// <summary>키 → 사용자가 토글한 펼침 상태. 없으면 정의의 collapsed 기본값을 따른다.</summary>
    private readonly Dictionary<string, bool> _parseExpanded = new(StringComparer.Ordinal);

    // ── 변경 하이라이트(CAN 모니터식) ──
    // 직전 수신과 값이 달라진 필드를 강조색으로 켰다가 잠시 뒤 끈다 — 흐르는 데이터에서
    // "무엇이 살아 움직이는가" 를 눈으로 잡게 한다. 수신 횟수 [n] 은 수신 자체가 변화이므로
    // 매 수신마다 깜빡인다(메시지가 살아있다는 표시).

    /// <summary>키 → 직전 수신과 값이 달라진 필드 인덱스들(최신 변화만 유지).</summary>
    private readonly Dictionary<string, HashSet<int>> _parseChangedFields = new(StringComparer.Ordinal);

    /// <summary>키 → 필드 변화 시각(하이라이트 수명 판정).</summary>
    private readonly Dictionary<string, DateTime> _parseChangedAt = new(StringComparer.Ordinal);

    /// <summary>키 → 마지막 수신 시각(카운터 [n] 깜빡임 판정).</summary>
    private readonly Dictionary<string, DateTime> _parseCountAt = new(StringComparer.Ordinal);

    private static readonly TimeSpan ParseHighlightSpan = TimeSpan.FromSeconds(5);

    private static bool IsHot(Dictionary<string, DateTime> at, string key) =>
        at.TryGetValue(key, out var t) && DateTime.Now - t < ParseHighlightSpan;

    /// <summary>
    /// 변경 하이라이트 배경: 남은 수명 동안 강조색 → 투명으로 <b>서서히</b> 사라진다(CAN 모니터의
    /// 감쇠 쉐이딩). WPF 색 애니메이션이라 재렌더 타이머가 필요 없다 — 시작만 시키면 컴포지션이
    /// 알아서 감쇠시키고, 다 꺼진 뒤에는 아무 비용도 없다. 렌더 도중(다른 키 수신) 다시 만들어져도
    /// 경과 시간만큼 옅어진 지점에서 이어 간다.
    /// </summary>
    private Brush? FadingHighlight(Dictionary<string, DateTime> at, string key)
    {
        if (!at.TryGetValue(key, out var t)) return null;
        TimeSpan age = DateTime.Now - t;
        TimeSpan remaining = ParseHighlightSpan - age;
        if (remaining <= TimeSpan.Zero) return null;

        Color full = Theme.Color("C.AccentDeep");
        byte alpha = (byte)(255 * remaining.Ticks / ParseHighlightSpan.Ticks);
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, full.R, full.G, full.B));
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation
            {
                To = System.Windows.Media.Color.FromArgb(0, full.R, full.G, full.B),
                Duration = new Duration(remaining),
            });
        return brush;
    }

    /// <summary>
    /// 체크 해제된 키를 뺀 활성 정의. 스캔·고정·렌더가 모두 이걸 쓴다 —
    /// 렌더만 거르면 "T12만 있는 라인"이 여전히 패널을 갱신해 빈 화면이 된다.
    /// </summary>
    private Dictionary<string, Core.Parsing.MessageSpec> ActiveSpecs()
    {
        var all = _parsers.ByKey;
        if (_state.ParseDisabledKeys.Count == 0)
            return new Dictionary<string, Core.Parsing.MessageSpec>(all, StringComparer.Ordinal);

        var active = new Dictionary<string, Core.Parsing.MessageSpec>(StringComparer.Ordinal);
        foreach (var (key, spec) in all)
            if (!_state.ParseDisabledKeys.Contains(key)) active[key] = spec;
        return active;
    }

    /// <summary>파싱 패널 표시 여부(셸 메뉴/툴바 체크 동기화용).</summary>
    public bool ParsePanelVisible => ParsePanel.Visibility == Visibility.Visible;

    public void ToggleParsePanel()
    {
        if (ParsePanelVisible) { SetParsePanelVisible(false); return; }

        _parsers.Load();   // 켤 때마다 다시 읽는다 — 정의 파일을 고치고 토글이 곧 리로드다
        if (_parsers.LastError is { } err) SetStatus(Loc.Format(err));

        SetParsePanelVisible(true);
        _parsePinned = false;
        ParseFollowButton.Visibility = Visibility.Collapsed;
        ParseTitle.ToolTip = _parsers.FilePath;
        BuildParseKeyFilter();
        // 누적 상태는 토글해도 유지된다. 숨겨진 동안 온 것은 _parseNextAbs 부터 따라잡는다
        // (첫 열기는 -1 이라 스크롤백 전체를 흡수 — 지나간 보고도 대시보드에 실린다).
        ScanNewLinesForParse();
        RenderParsePanel();
    }

    /// <summary>다른 정의 파일 선택(프로젝트마다 프로토콜이 다르다). 선택 즉시 리로드·재렌더.</summary>
    private void ParsePickFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.S("Parse.PickFileTip"),
            Filter = "JSON|*.json|All|*.*",
        };
        try
        {
            if (Path.GetDirectoryName(_parsers.FilePath) is { Length: > 0 } dir && Directory.Exists(dir))
                dlg.InitialDirectory = dir;
        }
        catch { }

        if (dlg.ShowDialog(OwnerWindow) != true) return;

        _parsers.SetPath(dlg.FileName);
        _state.ParserFilePath = dlg.FileName;
        _state.Save();

        _parsers.Load();
        if (_parsers.LastError is { } err) SetStatus(Loc.Format(err));
        ParseTitle.ToolTip = _parsers.FilePath;
        BuildParseKeyFilter();
        _parsePinned = false;
        ParseFollowButton.Visibility = Visibility.Collapsed;
        // 다른 프로토콜 정의로 갈아탔다 — 옛 정의로 해석된 누적 상태는 무의미하므로 함께 비운다.
        ClearParseState();
        ScanNewLinesForParse();
        RenderParsePanel();
    }

    /// <summary>정의 파일의 키마다 체크박스를 만든다(파일에 적힌 순서). 해제한 키는 전역 설정에 남는다.</summary>
    private void BuildParseKeyFilter()
    {
        ParseKeyFilter.Children.Clear();
        foreach (var spec in _parsers.Items)
        {
            var cb = new CheckBox
            {
                Content = spec.Key,   // loc:data — 프로토콜 키 그대로
                IsChecked = !_state.ParseDisabledKeys.Contains(spec.Key),
                Style = (Style)FindResource("AppCheckBox"),
                Margin = new Thickness(0, 2, 0, 2),   // 열 정렬은 WrapPanel.ItemWidth 가 담당
                Focusable = false,
                ToolTip = spec.Name.Length > 0 ? spec.Name : null,
            };
            string key = spec.Key;
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) _state.ParseDisabledKeys.Remove(key);
                else if (!_state.ParseDisabledKeys.Contains(key)) _state.ParseDisabledKeys.Add(key);
                ApplyParseFilterChange();
            };
            ParseKeyFilter.Children.Add(cb);
        }
    }

    /// <summary>필터가 바뀐 뒤 공통 처리: 저장하고 다시 그린다(누적 상태는 유지 — 다시 켜면 그대로 보인다).</summary>
    private void ApplyParseFilterChange()
    {
        _state.Save();
        RenderParsePanel();
    }

    /// <summary>전체 선택/해제. <b>현재 정의 파일의 키만</b> 건드린다 — 다른 정의 파일에서 해제해 둔 키를 지우지 않게.</summary>
    private void ParseSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var spec in _parsers.Items)
            _state.ParseDisabledKeys.Remove(spec.Key);
        BuildParseKeyFilter();
        ApplyParseFilterChange();
    }

    private void ParseSelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var spec in _parsers.Items)
            if (!_state.ParseDisabledKeys.Contains(spec.Key)) _state.ParseDisabledKeys.Add(spec.Key);
        BuildParseKeyFilter();
        ApplyParseFilterChange();
    }

    /// <summary>누적 상태·수신 횟수 전부 삭제. 스크롤백을 다시 흡수하지 않도록 스캔 위치는 버퍼 끝으로.</summary>
    private void ParseClear_Click(object sender, RoutedEventArgs e)
    {
        ClearParseState();
        if (_engine is not null)
        {
            var buffer = _engine.Buffer;
            lock (buffer.SyncRoot)
                _parseNextAbs = buffer.TrimmedCount + buffer.LineCount - 1;
        }
        RenderParsePanel();
    }

    private void ClearParseState()
    {
        _parseBlocks.Clear();
        _parseCounts.Clear();
        _parseExpanded.Clear();
        _parseChangedFields.Clear();
        _parseChangedAt.Clear();
        _parseCountAt.Clear();
    }

    private void SetParsePanelVisible(bool on)
    {
        if (on)
        {
            // 저장된 폭 복원 + 스플리터로 조절 가능하게 상·하한을 건다(0까지 끌면 다시 못 잡는다).
            // 상한은 사실상 화면이 정한다 — 터미널 열(*)이 최소 폭을 지키므로 무한정 커지지 않는다.
            ParseCol.MinWidth = 200;
            ParseCol.MaxWidth = 2000;
            ParseCol.Width = new GridLength(Math.Clamp(_parsePanelWidth, 200, 2000));
        }
        else
        {
            if (ParsePanelVisible) _parsePanelWidth = ParseCol.ActualWidth;   // 조절한 폭 기억
            ParseCol.MinWidth = 0;
            ParseCol.MaxWidth = double.PositiveInfinity;
            ParseCol.Width = new GridLength(0);
        }
        ParsePanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ParseSplitter.Visibility = ParsePanel.Visibility;
        McpStateChanged?.Invoke();   // 셸 체크 상태 갱신(전용 이벤트를 늘리는 대신 기존 크롬 갱신 신호를 재사용)
    }

    private void ParseClose_Click(object sender, RoutedEventArgs e) => ToggleParsePanel();

    /// <summary>선택 고정 해제 — 밀린 수신을 따라잡고 다시 최신을 따라간다.</summary>
    private void ParseFollow_Click(object sender, RoutedEventArgs e)
    {
        _parsePinned = false;
        ParseFollowButton.Visibility = Visibility.Collapsed;
        ScanNewLinesForParse();
        RenderParsePanel();
    }

    /// <summary>수신 처리 직후(RX 워커 스레드). UI 디스패치를 1건으로 병합해 수신 속도에 영향을 주지 않는다.</summary>
    private void QueueParseScan()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (Interlocked.Exchange(ref _parseScanQueued, 1) == 1) return;
            Dispatcher.BeginInvoke(ScanNewLinesForParse, DispatcherPriority.Background);
            return;
        }
        ScanNewLinesForParse();
    }

    /// <summary>
    /// 마지막으로 본 지점 이후의 <b>완성된</b> 줄에서 정의된 키를 찾아 키별 누적 상태를 갱신한다.
    /// 절대 라인 번호로 진행하므로 스크롤백이 잘려도 같은 줄을 두 번 세지 않는다(로거와 동일한 규칙).
    /// </summary>
    private void ScanNewLinesForParse()
    {
        Interlocked.Exchange(ref _parseScanQueued, 0);
        if (!ParsePanelVisible || _parsePinned || _engine is null) return;
        var specs = ActiveSpecs();
        if (specs.Count == 0) return;

        // 락 안에서는 <b>줄 텍스트만</b> 꺼낸다. 키 매칭은 스펙 수만큼 IndexOf·정규식을 돌리는
        // 일이라 락 안에서 하면 그동안 RX 워커가 engine.Receive 에서 같은 락을 기다린다 —
        // 패널을 처음 열 때는 스크롤백 전체가 대상이라 그 대기가 눈에 띈다.
        var fresh = new List<string>();
        string? carry;
        var buffer = _engine.Buffer;
        lock (buffer.SyncRoot)
        {
            long first = buffer.TrimmedCount;
            long endAbs = first + buffer.LineCount - 1;          // 마지막(진행 중) 줄 제외
            if (_parseNextAbs < first) _parseNextAbs = first;

            // 직전 줄: 버퍼에 남아 있으면 거기서, 잘렸거나 스캔 경계면 지난 스캔의 마지막 줄에서.
            // afterLine 정의(헤더 다음 줄에 값)가 줄 경계를 보기 때문에 필요하다.
            carry = _parseNextAbs - 1 >= first && _parseNextAbs - 1 < endAbs
                ? buffer.GetLine((int)(_parseNextAbs - 1 - first)).Text()
                : _parseCarryLine;

            for (long abs = _parseNextAbs; abs < endAbs; abs++)
                fresh.Add(buffer.GetLine((int)(abs - first)).Text());

            _parseNextAbs = Math.Max(_parseNextAbs, endAbs);
        }
        if (fresh.Count == 0) return;
        _parseCarryLine = fresh[^1];   // 다음 스캔의 첫 줄이 볼 직전 줄

        // 여기부터는 락 밖이다. ContainsAnyKey 로 한 번 거르고 ParseLine 으로 또 매칭하던 것을
        // ParseLine 한 번으로 합쳤다 — 매칭 없는 줄엔 빈 목록이 돌아온다(매칭 비용 절반).
        var now = DateTime.Now;
        string? prevLine = carry;
        bool touched = false;
        foreach (string line in fresh)   // 하이라이트 소멸은 색 애니메이션이 담당 — 타이머 없음
        {
            foreach (var block in Core.Parsing.MessageParser.ParseLine(line, specs, prevLine))
            {
                touched = true;
                // 직전 블록과 값이 달라진 필드를 표시(첫 수신은 '변화' 가 아니다 — 켜자마자
                // 스크롤백을 흡수할 때 전체가 파랗게 물드는 것을 막는다).
                if (_parseBlocks.TryGetValue(block.Key, out var prev))
                {
                    var changed = new HashSet<int>();
                    int common = Math.Min(prev.Fields.Count, block.Fields.Count);
                    for (int i = 0; i < common; i++)
                        if (!string.Equals(prev.Fields[i].Raw, block.Fields[i].Raw, StringComparison.Ordinal))
                            changed.Add(i);
                    for (int i = common; i < block.Fields.Count; i++)
                        changed.Add(i);   // 새로 생긴 필드도 변화다

                    if (changed.Count > 0)
                    {
                        _parseChangedFields[block.Key] = changed;
                        _parseChangedAt[block.Key] = now;
                    }
                }

                _parseBlocks[block.Key] = block;
                _parseCounts[block.Key] = _parseCounts.GetValueOrDefault(block.Key) + 1;
                _parseCountAt[block.Key] = now;   // 수신 자체가 변화 — [n] 이 깜빡인다
            }
            prevLine = line;
        }
        if (touched) RequestParseRender();
    }

    // 수신 경로 렌더 스로틀 — 스캔은 수신마다 하되 '그리기' 는 최소 간격으로 묶는다.
    // 카드 전량 재생성(수백 UI 요소)이라 매칭 라인이 연속으로 흐르면 UI 스레드를 통째로 먹는다.
    // 사용자 조작(토글·파일 교체·지우기·폭 변경)은 스로틀을 거치지 않고 즉시 그린다.
    private const int ParseRenderMinMs = 200;
    private DispatcherTimer? _parseRenderTimer;
    private long _parseLastRenderTick;      // Environment.TickCount64 — 단조 증가(시계 변경에 안전)
    private bool _parseRenderPending;

    private void RequestParseRender()
    {
        long since = Environment.TickCount64 - _parseLastRenderTick;
        if (since >= ParseRenderMinMs) { RenderParsePanel(); return; }

        _parseRenderPending = true;
        if (_parseRenderTimer is null)
        {
            _parseRenderTimer = new DispatcherTimer(DispatcherPriority.Background);
            _parseRenderTimer.Tick += (_, _) =>
            {
                _parseRenderTimer!.Stop();
                // 대기 중 패널을 닫았으면 버린다(다시 열 때 스캔이 따라잡는다).
                if (_parseRenderPending && ParsePanelVisible) RenderParsePanel();
            };
        }
        if (!_parseRenderTimer.IsEnabled)
        {
            _parseRenderTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, ParseRenderMinMs - since));
            _parseRenderTimer.Start();
        }
    }

    /// <summary>
    /// 터미널에서 텍스트를 선택하면(자동 복사 경로) 그 안의 메시지로 해당 키 섹션을 덮어쓰고 고정한다.
    /// 고정 동안은 새 수신이 반영되지 않는다(옛 메시지를 차분히 보라고 멈추는 것). 횟수는 세지 않는다 —
    /// 수신이 아니라 다시 보기다.
    /// </summary>
    private void MaybePinParse(string text)
    {
        if (!ParsePanelVisible) return;
        // 선택은 여러 줄일 수 있다(afterLine 정의는 줄 경계가 필요) — 줄 단위로 훑는다.
        var blocks = Core.Parsing.MessageParser.ParseText(text, ActiveSpecs());
        if (blocks.Count == 0) return;

        _parsePinned = true;
        ParseFollowButton.Visibility = Visibility.Visible;
        foreach (var block in blocks)
            _parseBlocks[block.Key] = block;
        RenderParsePanel();
    }

    private void ShowParsePlaceholder()
    {
        ParseHost.Children.Clear();
        var tb = new TextBlock
        {
            Style = (Style)FindResource("HintText"),
            Margin = new Thickness(2, 6, 2, 0),
            // WrapPanel 은 자식을 무한 폭으로 재기 때문에 MaxWidth 가 없으면 줄바꿈이 영영 안 된다
            MaxWidth = 460,
        };
        tb.Text = _parsers.ByKey.Count == 0
            ? Loc.F("Parse.NoSpecs", _parsers.FilePath)
            : Loc.S("Parse.Waiting");
        ParseHost.Children.Add(tb);
    }

    private bool IsParseExpanded(Core.Parsing.MessageSpec spec) =>
        _parseExpanded.TryGetValue(spec.Key, out bool on) ? on : !spec.Collapsed;

    // ── 카드 + 자동 다단 레이아웃 상수 ──
    // 열 하나 = 이름(128) + 값(~150). 카드 폭 = 열 수 × FieldColWidth + 안쪽 여백.
    // 행/열 설정을 사용자에게 받지 않는다 — 메시지마다 최적값이 달라 전역 설정은 맞을 수 없고,
    // 패널 폭(스플리터)이 곧 레이아웃 조절이다. 목표 행수만 고정한다.
    private const double FieldColWidth = 300;
    private const int TargetRows = 12;

    // 패널 글자 배율(Ctrl+휠, AppState 에 저장). 폭 상수들에 곱해져 글자와 배치가 같이 커진다.
    private const double ParseScaleMin = 0.7, ParseScaleMax = 2.0;
    private double _parseFontScale = 1.0;
    private double ParseFontPt => (double)FindResource("Font.Caption") * _parseFontScale;
    private double ParseColWidth => FieldColWidth * _parseFontScale;

    private int _parseLastCols = -1;   // 마지막 렌더의 가용 열 수(폭 변경 시 경계를 넘을 때만 재렌더)

    /// <summary>패널 폭이 열 경계(300px)를 넘을 때만 다시 그린다 — 드래그 중 매 픽셀 재렌더 방지.</summary>
    private void ParseHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!ParsePanelVisible || !e.WidthChanged) return;
        if (AvailableParseCols() != _parseLastCols) RenderParsePanel();
    }

    private int AvailableParseCols()
    {
        double w = ParseHost.ActualWidth;
        if (w < 1) w = Math.Max(200, _parsePanelWidth) - 24;   // 첫 렌더(레이아웃 전)엔 저장된 폭으로 추정
        return Math.Max(1, (int)(w / (ParseColWidth + 8)));
    }

    /// <summary>
    /// 누적 상태를 정의 파일 순서대로 <b>카드</b>로 그린다. 1열짜리 작은 카드(T12류)는 WrapPanel 이
    /// 자동으로 한 줄에 나란히 놓고, 필드가 많은 카드는 내부에서 다단(위→아래, 다음 열)으로 펼친다.
    /// 수신마다 전체를 다시 만들지만(1초 주기 수십~수백 TextBlock) WPF 에서 문제되지 않는 규모다.
    /// </summary>
    private void RenderParsePanel()
    {
        _parseLastRenderTick = Environment.TickCount64;
        _parseRenderPending = false;

        var specs = ActiveSpecs();
        var visible = _parsers.Items.Where(s => specs.ContainsKey(s.Key) && _parseBlocks.ContainsKey(s.Key)).ToList();
        if (visible.Count == 0) { ShowParsePlaceholder(); return; }

        int availCols = AvailableParseCols();
        _parseLastCols = availCols;

        ParseHost.Children.Clear();
        foreach (var spec in visible)
            ParseHost.Children.Add(BuildParseCard(spec, _parseBlocks[spec.Key], availCols));
    }

    private FrameworkElement BuildParseCard(Core.Parsing.MessageSpec spec, Core.Parsing.ParsedBlock block, int availCols)
    {
        bool expanded = IsParseExpanded(spec);
        var mono = (FontFamily)FindResource("MonoFont");

        // 제목 줄: "▾ T5 — 상태 보고  [123]" — 클릭으로 접고 펼친다.
        var header = new TextBlock
        {
            Background = Brushes.Transparent,   // 없으면 히트 테스트에서 빠져 클릭이 오지 않는다
            Cursor = Cursors.Hand,
            FontSize = ParseFontPt,
            FontWeight = FontWeights.SemiBold,
        };
        header.Inlines.Add(new System.Windows.Documents.Run(expanded ? "▾ " : "▸ ")
        { Foreground = Theme.Brush("TextFaint") });
        // 제목은 보라 — 변경 하이라이트가 파랑(AccentDeep)이라 제목까지 파랑이면 구분이 안 된다.
        header.Inlines.Add(new System.Windows.Documents.Run(
            block.Name.Length > 0 ? $"{block.Key} — {block.Name}" : block.Key)
        { Foreground = Theme.Brush("Purple") });
        // 수신 횟수: 수신 순간 강조가 켜지고 서서히 사라진다(메시지가 살아있다는 표시 —
        // CAN 모니터의 Count 열과 같은 관례). 글자색은 늘 그대로, 배경만 감쇠한다.
        var countRun = new System.Windows.Documents.Run($" [{_parseCounts.GetValueOrDefault(spec.Key)}] ")
        { FontFamily = mono, Foreground = Theme.Brush("Text") };
        if (FadingHighlight(_parseCountAt, spec.Key) is { } countBg) countRun.Background = countBg;
        else countRun.Foreground = Theme.Brush("TextMuted");
        header.Inlines.Add(new System.Windows.Documents.Run(" "));
        header.Inlines.Add(countRun);

        string key = spec.Key;
        var specRef = spec;
        header.MouseLeftButtonUp += (_, _) =>
        {
            _parseExpanded[key] = !IsParseExpanded(specRef);
            RenderParsePanel();
        };

        var body = new StackPanel();
        body.Children.Add(header);

        if (expanded)
        {
            // 직전 수신과 달라진 필드(하이라이트 수명 안일 때만)
            HashSet<int>? hot = IsHot(_parseChangedAt, spec.Key)
                && _parseChangedFields.TryGetValue(spec.Key, out var ch) ? ch : null;

            // 다단: 목표 행수를 채우면 옆 열로. 패널이 감당하는 열 수를 넘으면 행수를 늘려 맞춘다.
            int count = block.Fields.Count;
            int cols = Math.Clamp((count + TargetRows - 1) / TargetRows, 1, availCols);
            int rows = (count + cols - 1) / cols;

            var columnsGrid = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            for (int c = 0; c < cols; c++)
                columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ParseColWidth) });

            for (int c = 0; c < cols; c++)
            {
                var colGrid = new Grid { VerticalAlignment = VerticalAlignment.Top };
                colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128 * _parseFontScale) });
                colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (c > 0) colGrid.Margin = new Thickness(14, 0, 0, 0);   // 열 사이 간격

                int row = 0;
                for (int i = c * rows; i < Math.Min(count, (c + 1) * rows); i++)
                {
                    var f = block.Fields[i];
                    colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    var name = new TextBlock
                    {
                        Text = f.Name,
                        Style = (Style)FindResource("CaptionText"),
                        FontSize = ParseFontPt,   // 로컬 값이 스타일 Setter 를 이겨 배율이 적용된다
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 1, 8, 1),
                    };
                    Grid.SetRow(name, row); Grid.SetColumn(name, 0);
                    colGrid.Children.Add(name);

                    // 해석이 있으면 해석을 앞에, 원시 값을 흐리게 뒤에 — 원시 값은 항상 남긴다(검증 가능해야 한다).
                    var value = new TextBlock
                    {
                        FontFamily = mono,
                        FontSize = ParseFontPt,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 1, 0, 1),
                    };
                    // 직전 수신과 달라진 값: 강조 배경이 서서히 사라진다. 글자색은 바꾸지 않는다 —
                    // 배경이 옅어지는 도중에 글자색까지 바뀌면 두 번 깜빡이는 것처럼 보인다.
                    if (hot?.Contains(i) == true && FadingHighlight(_parseChangedAt, spec.Key) is { } bg)
                        value.Background = bg;
                    Brush mainFg = Theme.Brush("Text");
                    Brush subFg = Theme.Brush("TextFaint");

                    string raw = f.Raw.Length == 0 ? "—" : f.Raw;
                    if (f.Decoded is { } dec)
                    {
                        value.Inlines.Add(new System.Windows.Documents.Run(dec + (f.Unit is { } u1 ? " " + u1 : ""))
                        { Foreground = mainFg });
                        value.Inlines.Add(new System.Windows.Documents.Run($"  ({raw})")
                        { Foreground = subFg });
                    }
                    else
                    {
                        value.Inlines.Add(new System.Windows.Documents.Run(raw + (f.Unit is { } u2 ? " " + u2 : ""))
                        { Foreground = f.Raw.Length == 0 ? subFg : mainFg });
                    }
                    Grid.SetRow(value, row); Grid.SetColumn(value, 1);
                    colGrid.Children.Add(value);
                    row++;
                }

                Grid.SetColumn(colGrid, c);
                columnsGrid.Children.Add(colGrid);
            }
            body.Children.Add(columnsGrid);

            if (block.MissingCount > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = Loc.F("Parse.MissingFields", block.MissingCount),
                    Style = (Style)FindResource("CaptionText"),
                    FontSize = ParseFontPt,
                    Margin = new Thickness(0, 3, 0, 0),
                });
            }
        }

        // 카드: 접히면 제목 크기만큼만(작은 카드들이 한 줄에 모임), 펼치면 열 수만큼의 폭.
        return new Border
        {
            Background = Theme.Brush("Bg"),
            BorderBrush = Theme.Brush("BorderBrush2"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, expanded ? 8 : 6),
            Margin = new Thickness(0, 0, 8, 8),
            Child = body,
        };
    }

    // ── 세션 문맥(이 탭이 어떤 세션으로 열렸는지) ────────────────────────────────
    // 접속 값(속도·리셋·개행)과 달리 '어느 프로필로 열었나' 자체를 기억한다 —
    // 로그 파일 이름의 첫 칸과 로그 폴더가 여기서 온다.

    private string? _sessionName;
    private string? _logFolder;

    /// <summary>이 탭을 연 세션 이름(세션 없이 포트만 골라 열었으면 null).</summary>
    public string? SessionName => _sessionName;

    /// <summary>
    /// 세션으로 접속했을 때 그 세션이 지정한 것들을 <b>연결 뒤에 한 번에</b> 적용한다.
    /// 순서가 중요하다: 그룹 안내("그룹이 없습니다")가 "연결됨" 에 덮이지 않도록 연결 뒤에 오고,
    /// MCP 는 마지막이라 상태바에 파이프 이름이 남는다.
    /// </summary>
    public void ApplySession(string? name, string? commandGroup, string? logFolder, bool mcpOnOpen)
    {
        _sessionName = string.IsNullOrWhiteSpace(name) ? null : name!.Trim();
        _logFolder = string.IsNullOrWhiteSpace(logFolder) ? null : logFolder!.Trim();
        SetCommandGroup(commandGroup);
        if (mcpOnOpen) McpEnableOnOpen();
        RaiseTitle();
    }

    /// <summary>현재 선택된 그룹 이름(세션 저장 시 함께 기록).</summary>
    public string? CurrentCommandGroup =>
        _commands.FindGroup(_commandGroup)?.Name ?? (_commands.Groups.Count > 0 ? _commands.Groups[0].Name : null);

    private bool _syncingGroups; // SelectionChanged 재진입 방지

    private void SyncGroupSelector()
    {
        _syncingGroups = true;
        try
        {
            var names = _commands.GroupNames;
            GroupSelector.ItemsSource = names;
            // 그룹이 하나뿐이면 셀렉터를 감춰(기존 화면과 동일하게) 잡음을 줄인다.
            var vis = names.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            GroupSelector.Visibility = vis;
            GroupDivider.Visibility = vis;
            GroupLabel.Visibility = vis;
            string? cur = CurrentCommandGroup;
            GroupSelector.SelectedItem = cur;
            _commandGroup = cur;
        }
        finally { _syncingGroups = false; }
    }

    private void GroupSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingGroups) return;
        _commandGroup = GroupSelector.SelectedItem as string;
        RebuildCommandChips();
        RefreshMetrics(); // 상태바의 CMD:그룹 표시 갱신
        // 그룹을 고른 뒤에는 타이핑이 다시 터미널로 나가야 한다(type-through).
        // 콤보가 포커스를 받을 수 있게 되면서 필요해졌다 — 안 돌려주면 키 입력이 콤보로 간다.
        FocusTerminal();
    }

    private void RebuildCommandChips()
    {
        if (!_commandBarEnabled) return;   // 사용자가 Alt+B 로 끈 상태(비어서 감춘 것과 구분한다)
        ChipHost.Children.Clear();

        var items = _commands.CommandsOf(_commandGroup);
        // 저장된 명령이 없으면 바를 통째로 감춘다 — 안내 문구 한 줄이 화면 높이를 계속 먹느니
        // 없는 편이 낫다. 들어가는 길은 [명령] 메뉴의 '명령 편집' 으로 남아 있다.
        if (items.Count == 0)
        {
            CommandBar.Visibility = Visibility.Collapsed;
            return;
        }
        CommandBar.Visibility = Visibility.Visible;

        var style = (Style)FindResource("ChipButton");
        foreach (var cmd in items)
        {
            var captured = cmd;
            var btn = new Button
            {
                Content = ChipCaption(cmd),
                Style = style,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 0),
                Focusable = false, // 포커스를 가져가면 클릭 직후 타이핑이 어디로도 가지 않는다
                ToolTip = ChipTooltip(cmd),
                Tag = captured,
            };
            if (captured.IsFolder)
                btn.Click += (s, _) => ShowFolderMenu((Button)s!, captured);
            else
                btn.Click += (_, _) => RunSavedCommand(captured);
            ChipHost.Children.Add(btn);
        }
    }

    private static string ChipCaption(SavedCommand cmd) =>
        cmd.IsFolder ? cmd.Name + " ▾" : (cmd.Confirm ? "⚠ " + cmd.Name : cmd.Name);

    private static string ChipTooltip(SavedCommand cmd)
    {
        if (cmd.IsFolder)
            return Loc.F("Doc.FolderTip", cmd.Name, cmd.Items!.Count);
        if (cmd.IsMultiLine)
            return Loc.F("Doc.ChipTipSequence", cmd.Lines.Count, cmd.EffectiveDelayMs, cmd.Text);
        return Loc.F(cmd.Confirm ? "Doc.ChipTipConfirm" : "Doc.ChipTip", cmd.Text);
    }

    /// <summary>폴더 칩 클릭: 하위 명령 목록을 컨텍스트 메뉴로 띄워 고르게 한다(예: reset → sw/hw/wdt).</summary>
    private void ShowFolderMenu(Button anchor, SavedCommand folder)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var mono = (FontFamily)FindResource("MonoFont");
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Top,
            FontFamily = mono,
        };
        foreach (var sub in folder.Items!)
        {
            var captured = sub;
            var mi = new MenuItem
            {
                Header = captured.Confirm ? "⚠ " + captured.Name : captured.Name,
                FontFamily = mono,
                // 전송 문자열을 부제처럼 보여줘 어떤 명령인지 바로 알 수 있게 한다.
                InputGestureText = captured.Text,
                ToolTip = captured.Text,
            };
            // 폴더 칩을 Ctrl+클릭했으면 하위 선택도 '입력창에 채우기'로 동작(일관성).
            mi.Click += (_, _) => RunSavedCommand(captured, forceFill: ctrl);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    /// <summary>칩 클릭: 기본은 즉시 전송, Ctrl+클릭(또는 forceFill)은 입력창에 채우기(수정 후 전송).</summary>
    private void RunSavedCommand(SavedCommand cmd, bool forceFill = false)
    {
        if (forceFill || (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            InputBox.Text = cmd.Text;
            InputBox.CaretIndex = InputBox.Text.Length;
            InputBox.Focus();
            return;
        }

        if (!IsConnected) { SetStatus(Loc.S("Doc.NotConnectedCommand")); return; }

        if (cmd.Confirm)
        {
            // 기본 버튼을 취소로 둔다 — 스트레이 Enter 로 위험 명령(restart/erase)이 나가면 안 된다.
            var r = MessageBox.Show(OwnerWindow,
                Loc.F("Doc.CommandConfirm", cmd.Text), "UartTerminal",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (r != MessageBoxResult.OK) return;
        }

        var lines = cmd.Lines;
        if (lines.Count == 0) return;
        if (lines.Count == 1) { SendLine(lines[0]); return; }

        _ = RunSequenceAsync(cmd.Name, lines, cmd.EffectiveDelayMs);
    }

    /// <summary>여러 줄 명령이 도는 중인지. 겹쳐 돌면 두 시퀀스가 뒤섞여 나간다.</summary>
    private bool _sequenceRunning;

    /// <summary>
    /// 여러 줄 명령을 위에서 아래로 보낸다. 줄 사이에 <paramref name="delayMs"/> 만큼 쉰다.
    ///
    /// <para>중단 UI 는 없다(의도). 다만 <b>포트가 끊기면 남은 줄을 보내지 않는다</b> —
    /// 이건 취소 기능이 아니라, 죽은 포트로 계속 쏘지 않는다는 뜻이다.
    /// 탭을 닫아도 같은 이유로 멈춘다.</para>
    /// </summary>
    private async Task RunSequenceAsync(string name, IReadOnlyList<string> lines, int delayMs)
    {
        if (_sequenceRunning) { SetStatus(Loc.S("Doc.SequenceBusy")); return; }
        _sequenceRunning = true;
        try
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (_closed) return;
                if (!IsConnected)
                {
                    SetStatus(Loc.F("Doc.SequenceStopped", i + 1, lines.Count));
                    return;
                }

                SendLine(lines[i]);
                SetStatus(Loc.F("Doc.SequenceProgress", DisplayName(name), i + 1, lines.Count));

                // 마지막 줄 뒤에는 쉬지 않는다 — 기다릴 다음 줄이 없다.
                if (i < lines.Count - 1 && delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(true);
            }
        }
        finally { _sequenceRunning = false; }

        static string DisplayName(string n) => n.Length > 0 ? n : "…";   // loc:data
    }

    /// <summary>현재 입력창 내용을 명령으로 저장(휘발성 히스토리 → 영속 명령 승격 경로).</summary>
    public void SaveCurrentInputAsCommand()
    {
        string text = InputBox.Text.Trim();
        if (text.Length == 0)
        {
            SetStatus(Loc.S("Doc.NothingToSave"));
            return;
        }
        // 저장 직전에 파일을 다시 읽어 외부 손편집/다른 인스턴스의 변경을 통째로 덮어쓰지 않게 한다.
        string? group = _commandGroup;
        _commands.Load();
        if (!_commands.Add(new SavedCommand { Name = text, Text = text }, group))
        {
            SetStatus(Loc.FormatOrNull(_commands.LastError) ?? Loc.S("Doc.CommandSaveFailed"));
            return;
        }
        SetStatus(group is null ? Loc.F("Doc.CommandSaved", text) : Loc.F("Doc.CommandSavedInGroup", text, group));
    }

    private void SaveCommand_Click(object sender, RoutedEventArgs e) => SaveCurrentInputAsCommand();

    // ── 접속 프로필(세션) ────────────────────────────────────────────────────────

    /// <summary>현재 탭의 포트·속도를 이름 붙인 세션으로 저장(같은 이름이면 갱신).</summary>
    public void SaveCurrentAsSession()
    {
        if (string.IsNullOrEmpty(_portName))
        {
            SetStatus(Loc.S("Doc.NoConnectionToSave"));
            return;
        }

        // 기본 이름은 friendly name 이 아니라 포트명 — 사용자가 보드 별칭을 직접 붙이게 한다.
        string reset = _resetOnOpen ? Loc.S("Doc.SessionResetSuffix") : "";
        string mcp = McpEnabled ? Loc.S("Doc.SessionMcpSuffix") : "";   // 지금 켜져 있으면 세션에도 기록
        string nl = _nlRx == ReceiveNewline.CrLf && _nlTx == TransmitNewline.Cr
            ? "" : Loc.F("Doc.SessionNewlineSuffix", _nlRx.Label(), _nlTx.Label());
        // 이 탭이 세션으로 열렸으면 그 이름을 기본값으로(같은 이름 = 갱신) — 아니면 포트명.
        string? name = TextPromptDialog.Ask(OwnerWindow, Loc.S("Doc.SessionPromptTitle"),
            Loc.F("Doc.SessionPrompt", _portName, _params.BaudRate, reset + mcp + nl),
            _sessionName ?? _portName);
        if (name is null) return;

        string? group = CurrentCommandGroup; // 현재 탭이 쓰는 명령 그룹을 세션에 함께 기록(접속 시 자동 선택)
        _sessions.Load(); // 다른 인스턴스/손편집 반영 후 추가
        // 개행은 '현재 값'을 명시적으로 기록한다 — 나중에 기본값을 바꿔도 이 세션은 그대로 재현되게.
        if (!_sessions.AddOrReplace(new SessionProfile
        {
            Name = name,
            Port = _portName,
            Baud = _params.BaudRate,
            ResetOnOpen = _resetOnOpen,
            NewlineRx = _nlRx,
            NewlineTx = _nlTx,
            CommandGroup = group,
            McpOnOpen = McpEnabled,
            LogFolder = _logFolder,   // 마지막으로 로깅한(또는 세션이 지정한) 폴더를 이어서 기록
        }))
        {
            SetStatus(Loc.FormatOrNull(_sessions.LastError) ?? Loc.S("Doc.SessionSaveFailed"));
            return;
        }
        // 이제 이 탭은 이 세션으로 연 것과 같다 — 로그 파일 이름의 첫 칸이 곧바로 따라온다.
        _sessionName = name;
        SetStatus(Loc.F("Doc.SessionSaved", name, _portName, _params.BaudRate, reset + mcp + nl));
    }

    private void EditCommands_Click(object sender, RoutedEventArgs e)
        => CommandEditDialog.ShowEditor(_commands, OwnerWindow, _sessions, CurrentCommandGroup);

    // ── 명령(셸 메뉴에서 호출) ──────────────────────────────────────────────────

    public void Copy()
    {
        var text = _view?.GetSelectedText();
        if (!string.IsNullOrEmpty(text)) TrySetClipboard(text!);
    }

    public void Paste() => DoPaste();

    private void DoPaste()
    {
        if (!IsConnected) return;
        string text;
        try { text = Clipboard.GetText(); }
        catch { return; }
        if (string.IsNullOrEmpty(text)) return;

        if (text.Contains('\n') || text.Contains('\r'))
        {
            var r = MessageBox.Show(OwnerWindow,
                Loc.S("Doc.PasteConfirm"), "UartTerminal",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (r != MessageBoxResult.OK) return;
        }

        // 클립보드의 개행(CRLF/LF/CR)을 송신 개행 설정값 하나로 정규화한다.
        string nl = _nlTx.Text();
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", nl);
        Send(_txEncoding.GetBytes(text));
    }

    public void ClearScreen() => _engine?.Buffer.ClearScreen(_view?.Rows ?? 25);
    public void ClearBuffer() => _engine?.Buffer.Clear();
    public void ScrollEnd() => _view?.ScrollToEnd();

    // ── 연속 로깅(수신 원시 바이트 → 파일, 상한 없음) ─────────────────────────
    // 스크롤백(10,000줄 상한)의 1회 저장과 달리, 시작 시점부터 수신되는 대로 전부 남긴다.

    private Core.Logging.SessionLogger? _logger;

    /// <summary>연속 로깅 중인지(셸 메뉴가 시작/정지 문구를 고르는 데 쓴다).</summary>
    public bool IsLogging => _logger is not null;

    public void ToggleLogging()
    {
        if (_logger is not null) { StopLogging(); return; }

        if (_conn is null || string.IsNullOrEmpty(_portName))
        {
            SetStatus(Loc.S("Doc.LogNeedsConnection"));
            return;
        }

        // 기본 이름은 '세션_포트_날짜_시각' — 여러 포트를 동시에 로깅해도 파일만 보고 구분되게(§2.6)
        string defaultName = Core.Logging.LogFileName.Default(_sessionName, _portName, DateTime.Now);
        var opt = LogDialog.Ask(OwnerWindow, _state, defaultName, _logFolder);
        if (opt is null) return;

        try
        {
            var logger = new Core.Logging.SessionLogger(opt.Path, opt.Timestamps, opt.Append,
                                                        format: opt.Format);
            // 쓰기 실패는 RX 워커 스레드에서 알려온다 → UI 스레드로 마샬링해 정리·안내
            logger.Failed += msg => Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_logger, logger)) _logger = null;
                SetStatus(Loc.F("Doc.LogFailed", Loc.Format(msg)));
                RefreshMetrics();
            });
            bool screen = opt.Format == Core.Logging.LogFormat.Screen;

            // 화면 버퍼 포함: 놓친 앞부분(스크롤백에 남은 만큼)을 파일 머리에 싣는다.
            // tee 를 걸기 전에 써야 스냅샷과 라이브 수신의 순서가 꼬이지 않는다.
            if (opt.IncludeScreenBuffer)
                logger.AppendScreenSnapshot(SnapshotBufferText(completedOnly: screen));
            // 화면 모드의 기준점은 '지금 진행 중인 줄' — 스냅샷이 끝난 바로 그 자리다.
            if (screen && _engine is not null)
                logger.StartAt(_engine.Buffer);
            _logger = logger;
        }
        catch (Exception ex)
        {
            DiagLog.Exception("StartLogging", ex);
            SetStatus(Loc.F("Doc.LogStartFailed", ex.Message));
            return;
        }

        // 사용자가 고른 폴더를 이 탭의 로그 폴더로 삼는다 → [세션으로 저장] 시 함께 기록된다.
        try
        {
            if (Path.GetDirectoryName(opt.Path) is { Length: > 0 } dir) _logFolder = dir;
        }
        catch { /* 경로가 이상해도 로깅 자체는 이미 시작됐다 */ }

        SetStatus(Loc.F("Doc.LogStarted", opt.Path,
                        opt.Timestamps ? Loc.S("Doc.LogWithStamps") : ""), opt.Path);
        RefreshMetrics();
    }

    public void StopLogging()
    {
        var logger = _logger;
        if (logger is null) return;
        _logger = null;          // tee 는 null 체크로 즉시 무시된다
        // 화면 모드는 줄이 끝나야 쓰므로, 정지 시 진행 중이던 마지막 줄을 마저 남긴다.
        if (_engine is not null) logger.AppendRenderedLines(_engine.Buffer, flushPartial: true);
        logger.Dispose();
        SetStatus(Loc.F("Doc.LogStopped", logger.Path, logger.BytesWritten / 1024.0), logger.Path);
        RefreshMetrics();
    }

    /// <summary>
    /// 스크롤백 버퍼를 한 문자열로(버퍼 저장·로깅의 '화면 버퍼 포함'이 공유).
    /// </summary>
    /// <param name="completedOnly">
    /// true 면 <b>진행 중인 마지막 줄을 뺀다</b>. 화면 모드 로깅은 그 줄을 완성된 뒤 통째로 쓰므로,
    /// 스냅샷에도 넣으면 같은 줄이 반쪽·전체로 두 번 적힌다.
    /// </param>
    private string SnapshotBufferText(bool completedOnly = false)
    {
        if (_engine is null) return "";
        var sb = new StringBuilder();
        var buffer = _engine.Buffer;
        lock (buffer.SyncRoot)
        {
            int n = buffer.LineCount - (completedOnly ? 1 : 0);
            for (int i = 0; i < n; i++)
            {
                sb.Append(buffer.GetLine(i).Text());
                if (i < n - 1) sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>현재 스크롤백 버퍼(논리 라인 전체)를 텍스트 파일로 1회 저장(사용자 개시). 연속 로깅과는 별개.</summary>
    public void SaveVisibleLog()
    {
        if (_engine is null) { SetStatus(Loc.S("Doc.NothingToSaveLog")); return; }

        string snapshot = SnapshotBufferText();

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string port = string.IsNullOrEmpty(_portName) ? "log" : _portName;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.S("Doc.LogSaveTitle"),
            Filter = Loc.S("Doc.LogFilter"),
            FileName = $"UartTerminal-{port}-{stamp}.txt",
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;

        try
        {
            File.WriteAllText(dlg.FileName, snapshot, new UTF8Encoding(false));
            SetStatus(Loc.F("Doc.LogSaved", dlg.FileName));
        }
        catch (Exception ex)
        {
            DiagLog.Exception("SaveVisibleLog", ex);
            SetStatus(Loc.F("Doc.LogSaveFailed", ex.Message));
        }
    }

    /// <summary>
    /// Ctrl+휠 라우팅: 마우스가 파싱 패널 위면 패널 글자 배율, 그 밖이면 터미널 폰트.
    /// 터미널(가까이서 읽는 로그)과 패널(떨어져서 보는 대시보드)은 읽는 거리가 달라 크기를 따로 둔다.
    /// </summary>
    public void WheelFontZoom(int step)
    {
        if (ParsePanelVisible && ParsePanel.IsMouseOver) AdjustParseFont(step);
        else AdjustFont(step);
    }

    /// <summary>
    /// 파싱 패널 글자 배율 조절(10%p 씩, 70~200%). 글자만 키우면 이름이 잘리고 값이 접히므로
    /// 열 폭(FieldColWidth·이름 폭)도 같은 배율로 키워 배치를 유지한다.
    /// </summary>
    private void AdjustParseFont(int step)
    {
        double next = Math.Clamp(Math.Round(_parseFontScale + step * 0.1, 2), ParseScaleMin, ParseScaleMax);
        if (Math.Abs(next - _parseFontScale) >= 0.001)
        {
            _parseFontScale = next;
            _state.ParseFontScale = next;
            RenderParsePanel();
        }
        ShowZoomIndicator(Loc.F("Parse.Zoom", (int)Math.Round(next * 100)));
    }

    /// <summary>폰트 크기 조절(Ctrl+± / Ctrl+휠). 6~48pt 로 clamp, 크기를 잠깐 오버레이로 표시.</summary>
    public void AdjustFont(double delta)
    {
        if (_view is null) return;
        double next = Math.Clamp(_view.FontSize + delta, 6, 48);
        if (Math.Abs(next - _view.FontSize) >= 0.01)
        {
            _view.FontSize = next;
            _state.FontSize = next;
            RefreshMetrics();
        }
        ShowZoomIndicator(next); // 한계에 도달해 크기가 안 바뀌어도 현재 크기는 표시
    }

    // 폰트 크기 오버레이 + 상태 저장 디바운스(줌 제스처가 끝난 뒤 1회 저장).
    private DispatcherTimer? _zoomTimer;

    private void ShowZoomIndicator(double size) => ShowZoomIndicator($"{size:0.#} pt");

    private void ShowZoomIndicator(string text)
    {
        ZoomText.Text = text;
        ZoomIndicator.Visibility = Visibility.Visible;
        if (_zoomTimer is null)
        {
            _zoomTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
            _zoomTimer.Tick += (_, _) =>
            {
                _zoomTimer!.Stop();
                ZoomIndicator.Visibility = Visibility.Collapsed;
                try { _state.Save(); } catch { } // 연속 휠 중 매번 디스크 쓰기 대신 제스처 종료 시 1회
            };
        }
        _zoomTimer.Stop();
        _zoomTimer.Start();
    }

    public void FocusTerminal() => _view?.Focus();

    /// <summary>
    /// 언어가 바뀐 뒤 <b>코드가 조립한</b> 문자열을 다시 만든다(제목·메트릭·칩 바·툴팁).
    /// XAML 의 <c>{loc:Str}</c> 는 인덱서 바인딩이라 자동으로 갱신되지만, 여기서 문장을 만들어
    /// 필드에 담아 두는 것들은 알림을 받아야 한다 — <c>Loc.Changed</c> 에 구독자가 하나도 없어서
    /// 그 문장들이 옛 언어로 남아 있었다(주석은 이 방식을 전제로 쓰여 있었는데 배선이 빠졌다).
    /// </summary>
    public void RefreshLocalizedText()
    {
        RaiseTitle();
        RefreshMetrics();
        if (CommandBar.Visibility == Visibility.Visible) RebuildCommandChips();
    }

    /// <summary>라인별 수신 타임스탬프 표시 토글(전역 설정).</summary>
    public void SetTimestamps(bool on) { if (_view is not null) _view.ShowTimestamps = on; }

    // ── 개행 규약 / 제어선(ESP32 리셋·부트로더) ─────────────────────────────────

    /// <summary>이 탭의 개행 규약(세션에 저장되는 접속 속성).</summary>
    public ReceiveNewline NewlineRx => _nlRx;
    public TransmitNewline NewlineTx => _nlTx;

    /// <summary>
    /// 이 탭의 수신 개행 규약 변경(다음 수신분부터 적용 — 이미 그려진 화면은 바꾸지 않는다).
    /// 마지막으로 쓴 값도 갱신해 새 탭의 기본값이 되게 한다.
    /// </summary>
    public void SetReceiveNewline(ReceiveNewline mode)
    {
        _nlRx = mode;
        if (_engine is not null) _engine.ReceiveNewline = mode;
        _state.NewlineRx = mode;
        _state.Save();
        RefreshMetrics();
    }

    /// <summary>이 탭의 송신 개행 규약 변경(키 입력·입력바·칩·붙여넣기·AI 전송 모두 이 값을 쓴다).</summary>
    public void SetTransmitNewline(TransmitNewline mode)
    {
        _nlTx = mode;
        if (_bridge is not null) _bridge.TransmitNewline = mode;
        _state.NewlineTx = mode;
        _state.Save();
        RefreshMetrics();
    }

    /// <summary>이 탭의 '열 때 보드 리셋' 값(세션에 저장되는 접속 속성).</summary>
    public bool ResetOnOpen => _resetOnOpen;

    /// <summary>
    /// 이 탭의 '열 때 보드 리셋'을 바꾼다(다음 오픈부터 적용 — 지금 연결을 리셋하려면 Alt+R).
    /// 마지막으로 쓴 값도 갱신해 새 탭/다이얼로그의 기본값이 되게 한다.
    /// </summary>
    public void SetResetOnOpen(bool on)
    {
        _resetOnOpen = on;
        _params = MakeParams(_params.BaudRate);
        _state.ResetOnOpen = on;
        _state.Save();
        SetStatus(Loc.S(on ? "Doc.ResetOnOpenOn" : "Doc.ResetOnOpenOff"));
        RefreshMetrics();
    }


    // 리셋 시퀀스는 100ms+50ms 대기가 있어 비동기다. 중복 실행(연타)을 막는 가드.
    private bool _resetting;

    // ── 펌웨어 플래시(외부 도구에 포트 양보) ────────────────────────────────
    // 양보/복귀는 MCP uart_close/uart_open 과 <b>같은 컨트롤러 경로</b>를 쓴다 — 이미 검증된
    // 지연 Closed 콜백 무력화·자동 재연결 중단 로직을 그대로 재사용하기 위함이다.

    /// <summary>펌웨어 플래시 화면을 띄운다(연결이 없으면 안내만).</summary>
    public void ShowFlashDialog()
    {
        if (string.IsNullOrEmpty(_portName))
        {
            SetStatus(Loc.S("Flash.Status.NoPort"));
            MessageBox.Show(OwnerWindow, Loc.S("Flash.Msg.NoPort"),
                "UartTerminal", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FlashDialog.ShowFlash(OwnerWindow, _state, _portName,
            releasePort: ReleasePortForToolAsync,
            reopenPort: ReopenPortAfterToolAsync);
    }

    /// <summary>외부 도구(esptool)를 위해 포트를 놓는다. 이미 닫혀 있어도 성공으로 본다.</summary>
    private Task<bool> ReleasePortForToolAsync()
    {
        if (_conn is null) return Task.FromResult(false);
        var r = _conn.McpRelease();
        SetStatus(Loc.F("Doc.FlashRelease", _portName));
        return Task.FromResult(r.Ok);
    }

    /// <summary>
    /// 플래시가 끝난 뒤 포트를 되찾는다. esptool 이 핸들을 놓기까지 잠깐 걸릴 수 있어
    /// in_use 면 짧게 재시도한다(예전에 겪은 Dispose 지연과 같은 성격).
    /// </summary>
    private async Task<bool> ReopenPortAfterToolAsync()
    {
        if (_conn is null) return false;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            var r = _conn.McpReopen();
            if (r.Ok) return true;
            if (attempt == 0) SetStatus(Loc.F("Doc.FlashReopenWait", _portName));
            await Task.Delay(400);
        }
        return false;
    }

    /// <summary>하드웨어 리셋(EN 펄스) — 보드를 재부팅한다.</summary>
    public Task HardResetAsync() => RunControlSequenceAsync(EspResetSequence.HardReset, "Board.HardReset");

    /// <summary>부트로더(다운로드 모드) 진입 — IO0=LOW 상태로 리셋을 해제한다.</summary>
    public Task EnterBootloaderAsync() => RunControlSequenceAsync(EspResetSequence.Bootloader, "Board.Bootloader");

    /// <summary><paramref name="whatKey"/> 는 동작 이름의 번역 키(문장은 현재 언어로 조립).</summary>
    private async Task RunControlSequenceAsync(IReadOnlyList<ControlLineStep> steps, string whatKey)
    {
        string what = Loc.S(whatKey);
        if (_conn is null || !IsConnected)
        {
            SetStatus(Loc.F("Board.NotConnected", what));
            return;
        }
        if (_resetting) return;

        _resetting = true;
        SetStatus(Loc.F("Board.Running", what));
        try
        {
            bool ok = await _conn.ApplyControlLinesAsync(steps);
            SetStatus(ok ? Loc.F("Board.Done", what, _portName) : Loc.F("Board.Failed", what));
        }
        catch (Exception ex)
        {
            DiagLog.Exception(what, ex);
            SetStatus(Loc.F("Board.Error", what, ex.Message));
        }
        finally { _resetting = false; }
    }

    // ── 스크롤백 검색(Ctrl+F) ──────────────────────────────────────────────────
    // 논리 라인 버퍼에서 대소문자 무시 부분일치를 찾아 하이라이트하고 이전/다음으로 이동한다.
    // 매치는 검색 시점에 계산(절대 라인 번호로 저장 → 트림에도 안정). 새 수신분은 재검색 시 반영.

    private readonly List<TerminalView.SearchHit> _findHits = new();
    private int _findIndex = -1;

    /// <summary>찾기 바 열기(Ctrl+F). 기존 검색어가 있으면 재실행.</summary>
    public void ShowFind()
    {
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus();
        FindBox.SelectAll();
        if (!string.IsNullOrEmpty(FindBox.Text)) RunSearch();
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        _findHits.Clear();
        _findIndex = -1;
        _view?.ClearSearch();
        FocusTerminal();
    }

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();
    private void FindNext_Click(object sender, RoutedEventArgs e) => MoveFind(+1);
    private void FindPrev_Click(object sender, RoutedEventArgs e) => MoveFind(-1);
    private void FindBox_TextChanged(object sender, TextChangedEventArgs e) => RunSearch();

    private void FindBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                MoveFind((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1);
                e.Handled = true;
                break;
            case Key.Escape:
                CloseFind();
                e.Handled = true;
                break;
        }
    }

    private void RunSearch()
    {
        _findHits.Clear();
        string q = FindBox.Text;
        if (_engine is not null && !string.IsNullOrEmpty(q))
        {
            var buffer = _engine.Buffer;
            lock (buffer.SyncRoot)
            {
                long trimmed = buffer.TrimmedCount;
                int n = buffer.LineCount;
                for (int i = 0; i < n; i++)
                {
                    string text = buffer.GetLine(i).Text();
                    int idx = 0;
                    while ((idx = text.IndexOf(q, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                    {
                        _findHits.Add(new TerminalView.SearchHit(trimmed + i, idx, q.Length));
                        idx += q.Length; // 겹침 없이 다음
                    }
                }
            }
        }
        _findIndex = _findHits.Count > 0 ? 0 : -1;
        ApplyFind(scroll: _findIndex >= 0);
    }

    private void MoveFind(int dir)
    {
        if (_findHits.Count == 0) return;
        _findIndex = ((_findIndex < 0 ? 0 : _findIndex) + dir % _findHits.Count + _findHits.Count) % _findHits.Count;
        ApplyFind(scroll: true);
    }

    private void ApplyFind(bool scroll)
    {
        _view?.SetSearch(_findHits, _findIndex);
        FindCount.Text = _findHits.Count == 0
            ? (FindBox.Text.Length == 0 ? "" : Loc.S("Doc.FindNoMatch"))
            : $"{_findIndex + 1}/{_findHits.Count}";
        if (scroll && _findIndex >= 0) _view?.ScrollLineIntoView(_findHits[_findIndex].AbsLine);
    }

    // ── MCP ─────────────────────────────────────────────────────────────────────

    public void McpSetEnabled(bool on)
    {
        if (_bridge is null) return;
        _bridge.Enabled = on;
        if (on) ExposeToHttp(); else HideFromHttp();
        if (on && Mcp.McpHost.Server is { State: Mcp.McpHttpState.PortInUse } http)
            SetStatus(Loc.F("Doc.McpHttpPortInUse", http.Port));
        DiagLog.Info($"MCP {(on ? "활성화" : "비활성화")}: {_portName}");
        RaiseMcpState();
    }

    /// <summary>
    /// 이 탭의 포트를 앱 공용 HTTP 엔드포인트에 노출한다. 등록이 곧 노출이다 —
    /// 읽기 계열 툴에는 브리지 안에 활성 검사가 없어서, 표에 남아 있으면 읽힌다(Mcp/BridgeRegistry.cs).
    /// 노출이 0→1 이 되면 <see cref="Mcp.McpHost"/> 가 소켓을 연다.
    /// </summary>
    private void ExposeToHttp()
    {
        if (_bridge is null || _portName.Length == 0) return;
        if (string.Equals(_exposedPort, _portName, StringComparison.OrdinalIgnoreCase)) return;
        HideFromHttp();
        Mcp.McpHost.Registry.Register(_portName, _bridge);
        _exposedPort = _portName;
    }

    /// <summary>노출을 거둔다. 등록해 둔 이름으로 지운다 — 포트가 바뀐 뒤에도 옛 등록이 남지 않게.</summary>
    private void HideFromHttp()
    {
        if (_exposedPort is null || _bridge is null) return;
        Mcp.McpHost.Registry.Unregister(_exposedPort, _bridge);
        _exposedPort = null;
    }

    /// <summary>
    /// '열 때 MCP 켜기' 적용(포트 선택 창의 체크, 또는 세션 값). <b>켜는 방향만</b> 반영한다 —
    /// 체크가 꺼져 있다고 이미 켜 둔 서버를 끄면 재연결 한 번에 붙어 있던 AI 도구가 조용히 떨어진다.
    /// 켠 사실은 상태바로 알린다(자동으로 포트가 노출된 것을 모르고 지나가지 않게).
    /// </summary>
    public void McpEnableOnOpen()
    {
        if (McpEnabled) return;
        McpSetEnabled(true);
        if (McpEnabled) SetStatus(Loc.F("Doc.McpOnAtOpen", _portName));
    }

    public void McpSetReadOnly(bool ro)
    {
        if (_bridge is null) return;
        _bridge.ReadOnly = ro;
        RaiseMcpState();
    }

    /// <summary>
    /// 등록 명령을 복사한다. <b>PC 마다 달라지는 값이 하나도 없다</b> —
    /// 체크아웃 경로도 COM 번호도 들어가지 않아 저장소의 .mcp.json 에 넣어도 되고,
    /// 포트를 몇 개 열든 등록은 이 하나면 된다.
    /// </summary>
    public void McpCopyHttpCommand()
    {
        if (Mcp.McpHost.Server is not { } http) return;
        TrySetClipboard(http.RegistrationCommand);
        SetStatus(http.State == Mcp.McpHttpState.PortInUse
            ? Loc.F("Doc.McpHttpPortInUse", http.Port)
            : Loc.S("Doc.McpHttpCopied"));
    }

    // ── 정리 ─────────────────────────────────────────────────────────────────────

    /// <summary>탭/창이 닫힐 때 세션·MCP 정리. 세션 폐기·지연콜백 차단은 컨트롤러가 담당.</summary>
    public void CloseDocument()
    {
        _commands.Changed -= OnCommandsChanged; // 전역 스토어 구독 해지(닫힌 문서가 갱신을 붙잡지 않게)
        _reconnectTimer?.Stop();
        _watchdogTimer?.Stop();
        _zoomTimer?.Stop();
        _parseRenderTimer?.Stop();
        _toastTimer?.Stop();
        // 렌더 타이머(60Hz)를 끊는다. 이게 없으면 Dispatcher 가 타이머를 통해
        // 이 뷰 → 문서 → 엔진/브리지/세션 그래프 전체를 영구히 붙잡는다(탭을 닫아도).
        _view?.Shutdown();
        ViewHost.Child = null;
        // 연속 로깅 파일 닫기 — 화면 모드는 진행 중이던 줄을 먼저 마저 쓴다(플러시 포함)
        if (_logger is { } lg && _engine is not null) lg.AppendRenderedLines(_engine.Buffer, flushPartial: true);
        _logger?.Dispose();
        _logger = null;
        _conn?.CloseDocument();
        try { HideFromHttp(); } catch { }
        _closed = true;   // 진행 중인 여러 줄 전송을 멈춘다
    }

    // ── 스크롤바/상태/이벤트 ─────────────────────────────────────────────────────

    private void OnScrollMetrics(ScrollMetrics m)
    {
        VScroll.Maximum = Math.Max(0, m.TotalLines - m.ViewportRows);
        VScroll.ViewportSize = m.ViewportRows;
        VScroll.LargeChange = m.ViewportRows;
        VScroll.Value = m.TopLine;
        RefreshMetrics();
    }

    /// <summary>하단 메트릭 문자열을 현재 연결 상태 기준으로 다시 만들어 통지(연결/분리 전이 시에도 갱신되도록).</summary>
    private void RefreshMetrics()
    {
        string font = _view is null ? "" : $"  ·  {_view.FontSize:0.#}pt";
        // 명령 그룹이 여러 개일 때만 표시 — 지금 어느 세트가 적용됐는지 드롭다운을 열지 않아도 알 수 있게.
        string group = _commands.Groups.Count > 1 && CurrentCommandGroup is { } g ? $"  ·  CMD:{g}" : "";
        // 개행 규약은 기본값(RX CR+LF / TX CR)이 아닐 때만 표시 — 바꿔 놓은 걸 잊고 헤매지 않게.
        bool nlDefault = _nlRx == ReceiveNewline.CrLf && _nlTx == TransmitNewline.Cr;
        string nl = nlDefault ? "" : $"  ·  NL↓{_nlRx.Label()} ↑{_nlTx.Label()}";
        // 이 탭이 '열 때 리셋'인지 — 세션마다 다른 값이라 켜져 있을 때 상태바에 남긴다.
        string rst = _resetOnOpen ? "  ·  " + Loc.S("Doc.MetricsResetOnOpen") : "";
        // 연속 로깅 중 표시 — 로깅을 켜 둔 걸 잊고 파일이 무한히 커지지 않게 항상 보인다.
        string lg = _logger is not null ? "  ·  LOG" : "";
        // 연결돼 있으면 "포트  속도" 는 ConnectionLabel 로 따로 내보낸다 — 상태바가 그 부분만 눌리게 그린다.
        ConnectionLabel = IsConnected ? $"{_portName}  {_params.Summary()}" : null;
        MetricsMessage = IsConnected
            ? $"{rst}{lg}  ·  {_view?.Columns}×{_view?.Rows}{font}{group}{nl}  ·  UTF-8"
            : $"{Loc.S("Doc.MetricsNotConnected")}{rst}{lg}  ·  {_view?.Columns}×{_view?.Rows}{font}{group}{nl}";
        MetricsChanged?.Invoke(MetricsMessage);
    }

    /// <summary>상태바 앞쪽의 "COM27  460800 8N1". 연결돼 있을 때만 값이 있다(누르면 속도를 바꾼다).</summary>
    public string? ConnectionLabel { get; private set; }

    /// <summary>지금 통신 속도(bps).</summary>
    public int Baud => _params.BaudRate;

    /// <summary>
    /// 통신 속도만 바꿔 같은 포트를 다시 연다(상태바의 속도를 눌러 고른 경우).
    /// [재연결] 창을 거치지 않을 뿐 같은 경로다 — 닫고, 속도를 바꾸고, 다시 연다.
    /// MCP 노출·명령 그룹은 그대로다. '열 때 보드 리셋' 이 켜진 탭이면 다시 열 때 리셋도 한 번 일어난다.
    /// 연결이 끊겨 재연결을 기다리는 중이면 속도만 바꿔 두고, 다음 재연결이 새 속도로 연다.
    /// </summary>
    public void ChangeBaud(int baud)
    {
        if (_conn is null || baud == _params.BaudRate) return;
        bool wasOpen = IsConnected;
        _params = MakeParams(baud);
        if (wasOpen)
        {
            CloseCurrentSession();
            OpenSession();
        }
        SaveConnectionDefaults();
        RefreshMetrics();
        if (IsConnected) SetStatus(Loc.F("Doc.BaudChanged", _params.BaudRate, _portName));
    }

    private void VScroll_Scroll(object sender, ScrollEventArgs e) => _view?.SetTopLine((int)e.NewValue);

    private void TrySetClipboard(string text)
    {
        try { Clipboard.SetText(text); }
        catch (Exception ex) { DiagLog.Warn($"클립보드 설정 실패: {ex.Message}"); }
    }

    private void SetStatus(string text) => SetStatus(text, null);

    /// <summary>
    /// 상태 메시지 + (선택) 클릭하면 탐색기에서 열 파일 경로. 링크는 <b>이 메시지에만</b> 붙는다 —
    /// 다음 상태 메시지가 오면 자동으로 지워진다(옛 경로가 상태바에 남아 클릭되는 일이 없게).
    /// </summary>
    private void SetStatus(string text, string? linkPath)
    {
        StatusLinkPath = linkPath;
        if (linkPath is not null)
        {
            // 클릭할 것이 있는 메시지(로그 경로 등)는 '지속 상태' 다 — 상태바에 남겨야 누를 수 있다.
            StatusMessage = text;
            StatusChanged?.Invoke(text);
            return;
        }
        // 나머지는 지나가는 알림이다. 토스트로 띄우고 상태바는 비운다.
        ShowToast(text);
        StatusMessage = "";
        StatusChanged?.Invoke("");
    }

    // 토스트: 잠깐 떴다 사라지는 알림. 타이머 하나를 돌려 쓰고, 새 메시지가 오면 수명이 갱신된다.
    private DispatcherTimer? _toastTimer;
    private static readonly TimeSpan ToastLife = TimeSpan.FromSeconds(4);

    private void ShowToast(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        if (_toastTimer is null)
        {
            _toastTimer = new DispatcherTimer { Interval = ToastLife };
            _toastTimer.Tick += (_, _) => { _toastTimer!.Stop(); Toast.Visibility = Visibility.Collapsed; };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void RaiseTitle() => TitleChanged?.Invoke();
    private void RaiseMcpState() => McpStateChanged?.Invoke();
}
