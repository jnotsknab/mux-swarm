using System.Text.Json.Serialization;

namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// Puppet (computer use, <c>/puppet</c>), config block <c>puppet</c>: settings for when the user toggles it on (Mux sees
/// the whole desktop, or one monitor, and operates the real mouse and keyboard). The toggle itself is the opt-in.
/// </summary>
public sealed class PuppetConfig
{
    /// <summary>Set once the user accepted the first-use notice (Mux sees and controls the desktop); never asked again.</summary>
    [JsonPropertyName("consented")]
    public bool Consented { get; set; }

    /// <summary>Which screen area Puppet sees and controls: <c>auto</c> (default: the monitor holding the window in front,
    /// else the cursor's), <c>primary</c>, a 1-based monitor number (<c>"2"</c>), or <c>all</c> (the whole virtual desktop
    /// in one scaled image).</summary>
    [JsonPropertyName("monitor")]
    public string Monitor { get; set; } = "auto";

    /// <summary>After actions that change something, wait up to this many ms for the screen to react before the
    /// "after" screenshot (0 = no wait).</summary>
    [JsonPropertyName("settleMs")]
    public int SettleMs { get; set; } = 500;

    /// <summary>Realtime model for <c>/puppet live</c> (must accept image input on the Realtime API).</summary>
    [JsonPropertyName("liveModel")]
    public string LiveModel { get; set; } = "gpt-realtime-2.1";

    /// <summary><c>llmProviders[].name</c> for <c>/puppet live</c>; empty = the active provider.</summary>
    [JsonPropertyName("liveProvider")]
    public string LiveProvider { get; set; } = "";

    /// <summary>Most frames per second sent in live mode (frames are sent only when the screen changed).</summary>
    [JsonPropertyName("fps")]
    public double Fps { get; set; } = 2;

    /// <summary>Long edge, in pixels, of the frames the model sees (the screen is scaled down to fit).</summary>
    [JsonPropertyName("maxEdge")]
    public int MaxEdge { get; set; } = 1280;

    /// <summary>Most actions per minute; more are refused until the minute passes.</summary>
    [JsonPropertyName("maxActionsPerMinute")]
    public int MaxActionsPerMinute { get; set; } = 120;

    /// <summary>Global hotkey that stops Puppet at once (e.g. <c>ctrl+alt+end</c>).</summary>
    [JsonPropertyName("stopHotkey")]
    public string StopHotkey { get; set; } = "ctrl+alt+end";
}
