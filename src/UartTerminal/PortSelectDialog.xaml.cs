using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using UartTerminal.Core.Config;
using UartTerminal.Core.Serial;
using UartTerminal.Core.Terminal;

namespace UartTerminal;

/// <summary>
/// 연결 다이얼로그. 저장된 세션(프로필) 목록과 감지된 포트 목록을 함께 보여준다.
/// 세션을 고르면 폼(포트·속도)이 채워질 뿐이며 <b>확정 값은 항상 폼에서 읽는다</b> — 진실의 출처를 하나로 유지.
/// 세션을 쓰지 않는 사용자를 위해 "포트만 골라 바로 연결" 경로는 항상 노출한다(docs/design.md §2 철학).
/// </summary>
public partial class PortSelectDialog : Window
{
    /// <summary>목록은 <see cref="BaudRates.Common"/> 하나로 모았다 — 화면마다 다르면 안 된다.</summary>
    public static int[] BaudPresets => BaudRates.Common;

    public const int DefaultBaud = BaudRates.Default;

    private readonly SessionStore? _sessions;

    /// <summary>포트별 기억 속도(없으면 115200). null 이면 포트를 바꿔도 속도를 건드리지 않는다.</summary>
    private readonly Func<string, int>? _baudForPort;

    /// <summary>지금 속도 칸이 어느 포트 기준으로 채워졌는지. 같은 포트를 다시 고르면 속도를 건드리지 않는다.</summary>
    private string? _baudPort;

    /// <summary>세션 선택으로 지정된 포트(감지 목록에 없을 수도 있다 — 그 경우 자동 재연결 대기로 이어진다).</summary>
    private string? _sessionPort;

    /// <summary>세션 선택으로 지정된 명령 그룹(접속 확정 시 SelectedCommandGroup 으로 넘어간다).</summary>
    private string? _sessionCommandGroup;

    /// <summary>세션 선택으로 지정된 개행 규약(없으면 null → 현재 탭 값 유지).</summary>
    private ReceiveNewline? _sessionNewlineRx;
    private TransmitNewline? _sessionNewlineTx;

    /// <summary>세션 이름과 로그 폴더(로그 파일 기본 이름·저장 위치에 쓰인다).</summary>
    private string? _sessionName;
    private string? _sessionLogFolder;

    public PortInfo? SelectedPort { get; private set; }

    /// <summary>사용자가 고른 통신 속도. 취소 시 의미 없음.</summary>
    public int SelectedBaud { get; private set; } = DefaultBaud;

    /// <summary>이 연결에서 '열 때 보드 리셋'을 할지(세션에도 함께 저장되는 접속 속성). 취소 시 의미 없음.</summary>
    public bool SelectedResetOnOpen { get; private set; }

    /// <summary>세션으로 접속한 경우 그 세션에 연결된 명령 그룹(없으면 null → 그룹 자동 전환 안 함).</summary>
    public string? SelectedCommandGroup { get; private set; }

    /// <summary>
    /// 세션으로 접속한 경우 그 세션이 지정한 개행 규약. <b>null 이면 '지정 없음'</b> —
    /// 세션을 안 쓰고 포트만 골라 열었거나 세션에 값이 없을 때이며, 호출자는 현재 값을 그대로 유지한다.
    /// </summary>
    public ReceiveNewline? SelectedNewlineRx { get; private set; }
    public TransmitNewline? SelectedNewlineTx { get; private set; }

    /// <summary>
    /// '열 때 MCP 켜기' 체크. 기본은 켜짐이다 — 포트를 열면 AI 가 바로 쓸 수 있는 것이 기본 흐름이다.
    /// MCP 엔드포인트는 이 PC 안(127.0.0.1)에서만 열리므로 기본으로 켜도 밖에서 들어오지 못한다.
    /// 세션은 이 체크를 켜기만 하고 끄지는 않는다(SessionList_SelectionChanged 주석).
    /// </summary>
    public bool SelectedMcpOnOpen { get; private set; }

    /// <summary>세션으로 접속한 경우 그 세션의 이름(로그 파일 이름의 첫 칸). 아니면 null.</summary>
    public string? SelectedSessionName { get; private set; }

    /// <summary>세션으로 접속한 경우 그 세션의 로그 폴더(로깅 다이얼로그가 미리 채운다). 아니면 null.</summary>
    public string? SelectedLogFolder { get; private set; }

    public PortSelectDialog(string? preselectPort = null, int preselectBaud = DefaultBaud,
                            SessionStore? sessions = null, bool preselectResetOnOpen = false,
                            bool preselectMcpOnOpen = true, Func<string, int>? baudForPort = null)
    {
        InitializeComponent();
        _sessions = sessions;
        // preselectBaud 는 호출자가 preselectPort 기준으로 고른 값이다 — 처음 선택에서 덮지 않는다.
        _baudForPort = baudForPort;
        _baudPort = preselectPort;
        ResetOnOpenCheck.IsChecked = preselectResetOnOpen;
        SelectedResetOnOpen = preselectResetOnOpen;
        McpOnOpenCheck.IsChecked = preselectMcpOnOpen;
        SelectedMcpOnOpen = preselectMcpOnOpen;
        BuildBaudChips(preselectBaud);
        LoadSessions();
        RefreshPorts(preselectPort);
    }


    // ── 세션 ─────────────────────────────────────────────────────────────────────

    private void LoadSessions()
    {
        var items = _sessions?.Items ?? (IReadOnlyList<SessionProfile>)Array.Empty<SessionProfile>();
        // 저장된 세션이 없으면 섹션 자체를 숨겨, 세션을 쓰지 않는 사용자에겐 기존과 같은 화면이 되게 한다.
        SessionSection.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SessionList.ItemsSource = items;
    }

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteSessionButton.IsEnabled = SessionList.SelectedItem is SessionProfile;
        if (SessionList.SelectedItem is not SessionProfile s) return;

        // 세션은 '폼을 채우는 바로가기'다. 포트가 감지 목록에 있으면 그 항목을 선택하고,
        // 없으면 세션의 포트명을 기억해 두었다가 연결 시 사용한다(자동 재연결 대기로 이어짐).
        _sessionPort = s.Port;
        _baudPort = s.Port;   // 세션 속도가 칸을 채운다 — 같은 포트를 다시 골라도(새로고침 등) 덮지 않게
        _sessionCommandGroup = s.CommandGroup; // 접속 후 칩 바를 이 그룹으로 자동 전환
        _sessionNewlineRx = s.NewlineRx;       // 세션에 값이 있으면 접속 시 그 개행 규약으로 전환
        _sessionNewlineTx = s.NewlineTx;
        _sessionName = s.Name;
        _sessionLogFolder = s.LogFolder;
        SetBaud(s.Baud);
        ResetOnOpenCheck.IsChecked = s.ResetOnOpen; // 보드마다 다른 값 — 세션이 폼을 채운다
        // MCP 는 켜기만 한다. 예전 세션은 MCP 기본값(꺼짐)이 false 로 저장돼 있어서,
        // false 가 "일부러 끔" 인지 "그냥 기본값" 인지 구분할 수 없다. 끄려면 이 체크를 직접 푼다.
        if (s.McpOnOpen) McpOnOpenCheck.IsChecked = true;

        var match = (PortList.ItemsSource as IEnumerable<PortInfo>)?
            .FirstOrDefault(p => string.Equals(p.PortName, s.Port, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            PortList.SelectionChanged -= PortList_SelectionChanged; // 세션 선택이 지워지지 않게
            PortList.SelectedItem = match;
            PortList.SelectionChanged += PortList_SelectionChanged;
        }
        else
        {
            PortList.SelectionChanged -= PortList_SelectionChanged;
            PortList.SelectedItem = null;
            PortList.SelectionChanged += PortList_SelectionChanged;
        }
    }

    private void SessionList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SessionList.SelectedItem is SessionProfile) Accept();
    }

    private void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        if (_sessions is null || SessionList.SelectedItem is not SessionProfile s) return;

        var r = MessageBox.Show(this, Loc.F("Sess.ConfirmDelete", s.Display), "UartTerminal",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (r != MessageBoxResult.OK) return;

        if (!_sessions.Remove(s))
        {
            MessageBox.Show(this, Loc.FormatOrNull(_sessions.LastError) ?? Loc.S("Sess.DeleteFailed"),
                "UartTerminal", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        _sessionPort = null;
        LoadSessions();
    }

    // ── 포트 / 속도 ──────────────────────────────────────────────────────────────

    private void PortList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 사용자가 포트를 직접 고르면 세션 바로가기는 해제한다(폼이 실제 선택을 반영).
        if (PortList.SelectedItem is not PortInfo info) return;
        _sessionPort = null;
        SessionList.SelectedItem = null;

        // 포트를 바꿔 고르면 그 포트가 기억하는 속도로 맞춘다(기억이 없으면 115200).
        // 같은 포트면 손대지 않는다 — [새로고침]이 목록을 다시 채워도 사용자가 고친 속도가 남게.
        if (_baudForPort is not null && !string.Equals(info.PortName, _baudPort, StringComparison.OrdinalIgnoreCase))
        {
            _baudPort = info.PortName;
            SetBaud(_baudForPort(info.PortName));
        }
    }

    private void BuildBaudChips(int preselect)
    {
        BaudBox.ItemsSource = BaudRates.Common;
        SetBaud(preselect > 0 ? preselect : DefaultBaud);
    }

    /// <summary>
    /// 목록에 있으면 골라 주고, 없으면 글자로 넣는다 — 지난번에 직접 친 속도로 다시 열었을 때
    /// 값이 조용히 기본값으로 되돌아가면 안 된다.
    /// </summary>
    private void SetBaud(int baud)
    {
        SelectedBaud = baud;
        int at = Array.IndexOf(BaudRates.Common, baud);
        if (at >= 0) BaudBox.SelectedIndex = at;
        else { BaudBox.SelectedIndex = -1; BaudBox.Text = baud.ToString(CultureInfo.InvariantCulture); }
    }

    private void BaudBox_Picked(object sender, SelectionChangedEventArgs e)
    {
        if (BaudBox.SelectedItem is int b) SelectedBaud = b;
    }

    /// <summary>직접 친 값. 못 읽으면 조용히 되돌린다 — 잘못 친 채로 접속하면 원인을 찾기 어렵다.</summary>
    private void BaudBox_Typed(object sender, RoutedEventArgs e)
    {
        if (BaudRates.TryParse(BaudBox.Text, out int b)) SetBaud(b);
        else BaudBox.Text = SelectedBaud.ToString(CultureInfo.InvariantCulture);
    }

    private int CheckedBaud() => SelectedBaud;

    private void RefreshPorts(string? preselect)
    {
        var ports = PortEnumerator.Enumerate();
        PortList.ItemsSource = ports;
        // 목록이 비면 안내를 겹쳐 보인다(검은 상자만 남지 않게)
        PortListEmpty.Visibility = ports.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (ports.Count == 0)
            return;

        PortInfo? match = null;
        if (!string.IsNullOrEmpty(preselect))
            match = ports.FirstOrDefault(p => string.Equals(p.PortName, preselect, StringComparison.OrdinalIgnoreCase));

        PortList.SelectedItem = match ?? ports[0];
        PortList.Focus();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        string? current = (PortList.SelectedItem as PortInfo)?.PortName ?? _sessionPort;
        _sessions?.Load(); // 다른 인스턴스/손편집 반영
        LoadSessions();
        RefreshPorts(current);
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Accept();

    private void PortList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (PortList.SelectedItem is PortInfo) Accept();
    }

    private void Accept()
    {
        // 감지된 포트가 선택돼 있으면 그것을, 아니면 세션이 지정한(현재 없는) 포트명을 쓴다.
        PortInfo? port = PortList.SelectedItem as PortInfo;
        if (port is null && !string.IsNullOrEmpty(_sessionPort))
            port = new PortInfo(_sessionPort, null);

        if (port is null)
        {
            MessageBox.Show(this, Loc.S("Port.PickOne"), "UartTerminal", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SelectedPort = port;
        SelectedBaud = CheckedBaud();
        SelectedResetOnOpen = ResetOnOpenCheck.IsChecked == true;
        // 세션으로 접속한 경우에만 세션 값을 넘긴다(포트 목록에서 직접 고른 경우 현재 값 유지).
        bool viaSession = string.Equals(port.PortName, _sessionPort, StringComparison.OrdinalIgnoreCase);
        SelectedCommandGroup = viaSession ? _sessionCommandGroup : null;
        SelectedNewlineRx = viaSession ? _sessionNewlineRx : null;
        SelectedNewlineTx = viaSession ? _sessionNewlineTx : null;
        SelectedMcpOnOpen = McpOnOpenCheck.IsChecked == true;
        SelectedSessionName = viaSession ? _sessionName : null;
        SelectedLogFolder = viaSession ? _sessionLogFolder : null;
        DialogResult = true;
    }
}
