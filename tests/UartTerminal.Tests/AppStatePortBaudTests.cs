using System.Text.Json;

namespace UartTerminal.Tests;

/// <summary>
/// 포트별 통신 속도 기억. 예전에는 앱 전체에 값 하나(LastBaud)만 기억해서,
/// COM27 을 460800 으로 쓴 다음 COM4 를 열면 460800 이 미리 선택돼 글자가 깨졌다.
/// </summary>
public class AppStatePortBaudTests
{
    [Fact]
    public void UnknownPort_StartsAtDefault_NotAnotherPortsBaud()
    {
        var state = new AppState();
        state.RememberBaud("COM27", 460800);

        Assert.Equal(115200, state.BaudFor("COM4"));
        Assert.Equal(115200, state.BaudFor(null));
        Assert.Equal(115200, state.BaudFor(""));
    }

    [Fact]
    public void EachPort_KeepsItsOwnBaud()
    {
        var state = new AppState();
        state.RememberBaud("COM27", 460800);
        state.RememberBaud("COM4", 921600);
        state.RememberBaud("COM4", 74880);                  // 마지막 값이 이긴다

        Assert.Equal(460800, state.BaudFor("COM27"));
        Assert.Equal(74880, state.BaudFor("COM4"));
    }

    /// <summary>Windows 포트명은 대소문자를 가리지 않는다.</summary>
    [Fact]
    public void PortName_IsCaseInsensitive()
    {
        var state = new AppState();
        state.RememberBaud("com27 ", 460800);

        Assert.Equal(460800, state.BaudFor("COM27"));
        Assert.Equal(new[] { "COM27" }, state.PortBauds.Keys);
    }

    [Fact]
    public void Json_RoundTrips_AndDoesNotWriteLegacyBaud()
    {
        var state = new AppState();
        state.RememberBaud("COM4", 921600);

        string json = JsonSerializer.Serialize(state);
        var back = JsonSerializer.Deserialize<AppState>(json)!;
        back.Normalize();

        Assert.DoesNotContain("\"LastBaud\"", json);
        Assert.Equal(921600, back.BaudFor("COM4"));
    }

    /// <summary>
    /// 예전 파일의 전역 LastBaud 는 그 값으로 실제로 연 LastPort 의 기억으로만 옮긴다.
    /// 다른 포트는 기억이 없으니 115200 이다.
    /// </summary>
    [Fact]
    public void LegacyLastBaud_MovesToLastPortOnly()
    {
        var state = JsonSerializer.Deserialize<AppState>("""{"LastPort":"COM27","LastBaud":460800}""")!;
        state.Normalize();

        Assert.Equal(460800, state.BaudFor("COM27"));
        Assert.Equal(115200, state.BaudFor("COM4"));
        Assert.Null(state.LegacyLastBaud);
    }

    /// <summary>포트별 기억이 이미 있으면 옛 값으로 덮지 않는다.</summary>
    [Fact]
    public void LegacyLastBaud_IsIgnored_WhenPortMemoryExists()
    {
        var state = JsonSerializer.Deserialize<AppState>(
            """{"LastPort":"COM27","LastBaud":9600,"PortBauds":{"COM27":460800}}""")!;
        state.Normalize();

        Assert.Equal(460800, state.BaudFor("COM27"));
    }

    /// <summary>손으로 고친 파일: 소문자 키는 맞추고, 0·음수는 버린다(기본값으로 연다).</summary>
    [Fact]
    public void Normalize_FixesHandEditedEntries()
    {
        var state = JsonSerializer.Deserialize<AppState>(
            """{"PortBauds":{"com4":921600,"COM9":0,"COM10":-5}}""")!;
        state.Normalize();

        Assert.Equal(921600, state.BaudFor("COM4"));
        Assert.Equal(115200, state.BaudFor("COM9"));
        Assert.Equal(115200, state.BaudFor("COM10"));
        Assert.Equal(new[] { "COM4" }, state.PortBauds.Keys);
    }
}
