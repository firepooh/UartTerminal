using System.Text;
using UartTerminal;
using UartTerminal.Core.Serial;
using UartTerminal.Core.Terminal;
using UartTerminal.Mcp;

namespace UartTerminal.Tests;

/// <summary>
/// 연결 수명주기 상태머신(ConnectionController) 회귀 테스트.
/// 이번 프로젝트의 자동 재연결 리뷰에서 나온 확정 결함 9건(지연 콜백 재무장, 전역 토글, MCP 양보 등)을
/// 가짜 세션 + 수동 이벤트/틱으로 결정론적으로 재현해 고정한다.
/// </summary>
public class ConnectionControllerTests
{
    /// <summary>가짜 세션 팩토리 + 동기 post 로 컨트롤러를 구동하는 테스트 하네스.</summary>
    private sealed class Harness
    {
        public readonly List<FakeSerialSession> Created = new();
        public FakeOpenMode NextMode = FakeOpenMode.Success;
        public bool AutoReconnect = true;
        public string Port = "COM8";
        public readonly ConnectionController Ctl;
        public readonly UartBridge Bridge;

        /// <summary>가짜 시계. 재시도 대기가 이 시각을 올린다 — 실제로 기다리지 않는다.</summary>
        public long NowMs = 1_000_000;
        public int Sleeps;

        /// <summary>이 시각 전까지는 포트가 아직 안 놓인 것으로 본다(닫은 직후 Windows 가 쥐고 있는 동안).</summary>
        public long BusyUntilMs;

        public Harness()
        {
            var engine = new TerminalEngine(new UTF8Encoding(false));
            var bridge = Bridge = new UartBridge(engine);
            Ctl = new ConnectionController(
                engine, bridge,
                factory: () =>
                {
                    var mode = NowMs < BusyUntilMs ? FakeOpenMode.InUse : NextMode;
                    var f = new FakeSerialSession(Port) { OpenMode = mode };
                    Created.Add(f);
                    return f;
                },
                portName: () => Port,
                post: a => a(),                 // 동기 실행(테스트에서 즉시 처리)
                autoReconnect: () => AutoReconnect,
                notify: () => { },
                status: _ => { },
                sleep: ms => { Sleeps++; NowMs += ms; },
                nowMs: () => NowMs);
        }

        public FakeSerialSession Last => Created[^1];
    }

    // ── 기본 오픈 ────────────────────────────────────────────────────────────────

    [Fact]
    public void Open_Success_Connects()
    {
        var h = new Harness();
        Assert.Equal(OpenOutcome.Success, h.Ctl.Open());
        Assert.True(h.Ctl.IsConnected);
    }

    [Fact]
    public void Open_InUse_DoesNotConnect()
    {
        var h = new Harness { NextMode = FakeOpenMode.InUse };
        Assert.Equal(OpenOutcome.InUse, h.Ctl.Open());
        Assert.False(h.Ctl.IsConnected);
    }

    /// <summary>
    /// 실패한 오픈이 MCP 링버퍼를 지우면 안 된다. 장치가 분리되면 자동 재연결이 1.5초마다
    /// Open 을 재시도하는데(esptool 이 포트를 쥔 동안 계속 InUse), Attach 가 무조건 버퍼를 지우던 탓에
    /// <b>분리 직전의 패닉 로그가 첫 재시도에서 사라졌다</b> — AI 가 읽어야 할 바로 그 데이터다.
    /// </summary>
    [Fact]
    public void FailedReopen_DoesNotEraseRingBuffer()
    {
        var h = new Harness();
        Assert.Equal(OpenOutcome.Success, h.Ctl.Open());
        h.Last.EmitData(Encoding.ASCII.GetBytes("panic: LoadProhibited\n"));
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);

        h.NextMode = FakeOpenMode.InUse;          // 외부 도구가 포트를 쥐고 있다
        h.Ctl.ReconnectTick(portExists: true);    // 재시도 → 실패
        h.Ctl.ReconnectTick(portExists: true);    // 한 번 더

        var r = h.Bridge.Read(cursor: null, maxBytes: 200, stripAnsi: true);
        Assert.Contains("panic", r.Data);
    }

    /// <summary>오픈이 성공하면 링버퍼는 새 세션 기준으로 초기화된다(기존 계약 유지).</summary>
    [Fact]
    public void SuccessfulReopen_ResetsRingBuffer()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.EmitData(Encoding.ASCII.GetBytes("stale\n"));
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);

        h.Ctl.ReconnectTick(portExists: true);    // 성공

        var r = h.Bridge.Read(cursor: null, maxBytes: 200, stripAnsi: true);
        Assert.Equal("", r.Data);
    }

    // ── 방금 닫은 포트를 곧바로 다시 열기(속도 변경·재연결·세션 적용) ─────────────

    /// <summary>
    /// v1.17.0 결함: 상태바에서 속도를 바꾸면 닫자마자 다시 여는데, Windows 가 포트를 놓기까지 수십 ms 가 걸려
    /// "다른 프로그램이 사용 중" 으로 실패하고 연결이 끊겼다(CP210x 실측 60번 중 56번 실패).
    /// </summary>
    [Fact]
    public void UserOpen_RightAfterOwnClose_RetriesUntilPortIsReleased()
    {
        var h = new Harness();
        h.Ctl.OpenUserInitiated();

        h.Ctl.CloseCurrentSession();
        h.BusyUntilMs = h.NowMs + 41;             // 실측 최댓값
        Assert.Equal(OpenOutcome.Success, h.Ctl.OpenUserInitiated());

        Assert.True(h.Ctl.IsConnected);
        Assert.InRange(h.Sleeps, 1, 5);
    }

    /// <summary>연결 해제 직후 다시 연결해도 같다(탭의 점을 연달아 누르는 경우).</summary>
    [Fact]
    public void UserOpen_RightAfterDisconnect_Retries()
    {
        var h = new Harness();
        h.Ctl.OpenUserInitiated();

        h.Ctl.Disconnect();
        h.BusyUntilMs = h.NowMs + 41;
        Assert.Equal(OpenOutcome.Success, h.Ctl.OpenUserInitiated());
    }

    /// <summary>끝내 안 열리면 정해진 시간만 기다리고 알린다 — 화면이 하염없이 멈추면 안 된다.</summary>
    [Fact]
    public void UserOpen_GivesUp_AfterReleaseWindow()
    {
        var h = new Harness();
        h.Ctl.OpenUserInitiated();

        h.Ctl.CloseCurrentSession();
        long closedAt = h.NowMs;
        h.NextMode = FakeOpenMode.InUse;          // 그 사이 다른 프로그램이 가져갔다
        Assert.Equal(OpenOutcome.InUse, h.Ctl.OpenUserInitiated());

        Assert.False(h.Ctl.IsConnected);
        Assert.InRange(h.NowMs - closedAt, 900, 1100);
    }

    /// <summary>다른 프로그램이 쥔 포트는 기다려도 소용없다 — 처음 여는 포트는 바로 알린다.</summary>
    [Fact]
    public void UserOpen_PortHeldByOthers_FailsWithoutWaiting()
    {
        var h = new Harness { NextMode = FakeOpenMode.InUse };

        Assert.Equal(OpenOutcome.InUse, h.Ctl.OpenUserInitiated());
        Assert.Equal(0, h.Sleeps);
    }

    /// <summary>방금 닫은 것은 COM8 이고 여는 것은 COM9 다 — COM9 를 쥔 것은 우리가 아니다.</summary>
    [Fact]
    public void UserOpen_DifferentPort_FailsWithoutWaiting()
    {
        var h = new Harness();
        h.Ctl.OpenUserInitiated();

        h.Ctl.CloseCurrentSession();
        h.Port = "COM9";
        h.NextMode = FakeOpenMode.InUse;
        Assert.Equal(OpenOutcome.InUse, h.Ctl.OpenUserInitiated());
        Assert.Equal(0, h.Sleeps);
    }

    /// <summary>닫은 지 오래됐으면 '사용 중' 은 다른 프로그램 탓이다.</summary>
    [Fact]
    public void UserOpen_LongAfterOwnClose_FailsWithoutWaiting()
    {
        var h = new Harness();
        h.Ctl.OpenUserInitiated();

        h.Ctl.CloseCurrentSession();
        h.NowMs += 5_000;
        h.NextMode = FakeOpenMode.InUse;
        Assert.Equal(OpenOutcome.InUse, h.Ctl.OpenUserInitiated());
        Assert.Equal(0, h.Sleeps);
    }

    // ── 종료 사유별 판단 ─────────────────────────────────────────────────────────

    [Fact]
    public void DeviceRemoved_StartsAutoReconnect_WhenEnabled()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);
        Assert.False(h.Ctl.IsConnected);
        Assert.True(h.Ctl.IsReconnecting);
    }

    [Fact]
    public void DeviceRemoved_NoReconnect_WhenDisabled()
    {
        var h = new Harness { AutoReconnect = false };
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);
        Assert.False(h.Ctl.IsReconnecting);
    }

    [Fact]
    public void UserClosed_StopsReconnect()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.UserClosed);
        Assert.False(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsReconnecting);
    }

    // ── 지연/낡은 Closed 콜백 무력화 (핵심 불변식) ───────────────────────────────

    // F1/F3: 탭/문서 닫힘 후 지연 도착한 DeviceRemoved 는 자동 재연결을 재무장하지 않는다(좀비 타이머 방지).
    [Fact]
    public void DelayedDeviceRemoved_AfterCloseDocument_DoesNotReArm()
    {
        var h = new Harness();
        h.Ctl.Open();
        var s = h.Last;
        h.Ctl.CloseDocument();
        s.SimulateClosed(SerialCloseReason.DeviceRemoved); // 최대 1.5s 늦게 도착하는 콜백
        Assert.False(h.Ctl.IsReconnecting);
    }

    // F7/F8: 사용자 해제 후 지연 도착한 DeviceRemoved 는 무시된다.
    [Fact]
    public void DelayedDeviceRemoved_AfterUserDisconnect_IsIgnored()
    {
        var h = new Harness();
        h.Ctl.Open();
        var s = h.Last;
        h.Ctl.Disconnect();                                // _session 즉시 null → 낡은 콜백 무시됨
        s.SimulateClosed(SerialCloseReason.DeviceRemoved);
        Assert.False(h.Ctl.IsReconnecting);
    }

    // 현재 세션이 아닌(교체된) 세션의 콜백은 상태를 건드리지 않는다.
    [Fact]
    public void StaleCallback_FromNonCurrentSession_IsIgnored()
    {
        var h = new Harness();
        h.Ctl.Open();
        var a = h.Last;
        a.SimulateClosed(SerialCloseReason.DeviceRemoved); // A 제거 → 재연결 대기
        Assert.True(h.Ctl.IsReconnecting);
        h.Ctl.ReconnectTick(portExists: true);             // B 오픈
        var b = h.Last;
        Assert.NotSame(a, b);
        Assert.True(h.Ctl.IsConnected);

        a.SimulateClosed(SerialCloseReason.DeviceRemoved); // A 의 낡은 콜백 — 무시돼야
        Assert.True(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsReconnecting);
    }

    // ── 자동 재연결 tick ─────────────────────────────────────────────────────────

    // F2/F9: 대기 중 다른 창에서 전역 자동재연결을 끄면 다음 tick 에 스스로 종료(포트를 열지 않는다).
    [Fact]
    public void ReconnectTick_Stops_WhenAutoReconnectDisabledMidWait()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);
        Assert.True(h.Ctl.IsReconnecting);

        h.AutoReconnect = false;                 // 다른 창에서 토글 OFF
        h.Ctl.ReconnectTick(portExists: true);
        Assert.False(h.Ctl.IsReconnecting);
        Assert.False(h.Ctl.IsConnected);
    }

    [Fact]
    public void ReconnectTick_KeepsWaiting_WhenPortAbsent()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);
        h.Ctl.ReconnectTick(portExists: false);
        Assert.True(h.Ctl.IsReconnecting);
    }

    [Fact]
    public void ReconnectTick_Reopens_WhenPortReturns()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Last.SimulateClosed(SerialCloseReason.DeviceRemoved);
        h.Ctl.ReconnectTick(portExists: true);
        Assert.True(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsReconnecting);
    }

    // ── 유휴 케이블 뽑기 감지(포트 사라짐 감시) ──────────────────────────────────

    [Fact]
    public void HandlePortVanished_WhenConnected_StartsAutoReconnect()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Ctl.HandlePortVanished();
        Assert.False(h.Ctl.IsConnected);
        Assert.True(h.Ctl.IsReconnecting);
    }

    [Fact]
    public void HandlePortVanished_RespectsAutoReconnectDisabled()
    {
        var h = new Harness { AutoReconnect = false };
        h.Ctl.Open();
        h.Ctl.HandlePortVanished();
        Assert.False(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsReconnecting);
    }

    [Fact]
    public void HandlePortVanished_WhenNotConnected_IsNoOp()
    {
        var h = new Harness();
        h.Ctl.HandlePortVanished(); // 연결된 적 없음
        Assert.False(h.Ctl.IsReconnecting);
        Assert.False(h.Ctl.IsConnected);
    }

    // ── MCP 포트 양보/재개 ───────────────────────────────────────────────────────

    [Fact]
    public void McpRelease_SuppressesReconnect_AndFlagsReleased()
    {
        var h = new Harness();
        h.Ctl.Open();
        var s = h.Last;

        var r = h.Ctl.McpRelease();
        Assert.True(r.Ok);
        Assert.Equal("closed", r.State);
        Assert.True(h.Ctl.IsPortReleased);
        Assert.False(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsReconnecting);

        s.SimulateClosed(SerialCloseReason.DeviceRemoved); // 양보한 세션의 지연 콜백
        Assert.False(h.Ctl.IsReconnecting);                // 재무장 금지
    }

    [Fact]
    public void McpReopen_AfterRelease_Reconnects_ClearsReleased()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Ctl.McpRelease();

        var r = h.Ctl.McpReopen();
        Assert.True(r.Ok);
        Assert.Equal("open", r.State);
        Assert.True(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsPortReleased);
    }

    [Fact]
    public void McpReopen_ReturnsInUse_WhenPortStillBusy()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Ctl.McpRelease();
        h.NextMode = FakeOpenMode.InUse;         // esptool 이 아직 점유 중
        var r = h.Ctl.McpReopen();
        Assert.False(r.Ok);
        Assert.Equal("in_use", r.State);
    }

    [Fact]
    public void UserOpen_AfterRelease_ClearsReleasedFlag()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Ctl.McpRelease();
        Assert.True(h.Ctl.IsPortReleased);

        h.Ctl.OpenUserInitiated();
        Assert.True(h.Ctl.IsConnected);
        Assert.False(h.Ctl.IsPortReleased);
    }

    // 사용자 재연결이 실패해도 'AI 양보' 상태가 남지 않는다.
    [Fact]
    public void FailedUserOpen_DoesNotLeaveReleasedFlag()
    {
        var h = new Harness();
        h.Ctl.Open();
        h.Ctl.McpRelease();
        h.NextMode = FakeOpenMode.InUse;
        h.Ctl.OpenUserInitiated();
        Assert.False(h.Ctl.IsPortReleased);
        Assert.False(h.Ctl.IsConnected);
    }
}
