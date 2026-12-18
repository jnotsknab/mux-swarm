using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI final polish: one composer control height and radius, 44px touch hit areas, a themed focus ring,
/// the ask_user card (numbered rows, key hints, custom answer in the card), the Mux-mark working glyph,
/// the phone masthead overflow menu, empty states, named transitions, the type tokens and one icon stroke.
/// </summary>
public class WebUiFinalPolishTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private static string Fn(string name)
    {
        int i = Html.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(i >= 0, name);
        int j = Html.IndexOf("\n  }\n", i, StringComparison.Ordinal);
        return Html[i..j];
    }

    [Fact]
    public void Composer_OneControlHeight_OneRadius_SquareIconButtons_TeachingPlaceholder()
    {
        Assert.Contains("--mux-control-h: 32px;", Html);
        Assert.Contains(".input-area :is(.session-btn, .model-btn, .mux-cchip, .send-btn) { height: var(--mux-control-h); min-height: var(--mux-control-h); border-radius: var(--radius); }", Html);
        Assert.Contains(".input-area :is(.mic-btn, .upload-btn, .mux-ccollapse) { width: var(--mux-control-h); height: var(--mux-control-h); border-radius: var(--radius); }", Html);
        Assert.Contains("placeholder=\"Message, / for commands, @ for files\"", Html);
        Assert.Contains("'Message, / commands, @ files' : 'Message, / for commands, @ for files'", Html);
        Assert.DoesNotContain("Type a message or /command...", Html);
    }

    [Fact]
    public void CoarsePointers_Get44pxHitAreas_WithoutAVisualChange()
    {
        Assert.Contains("@media (pointer: coarse) {", Html);
        Assert.Contains("content: ''; position: absolute; left: 50%; top: 50%; width: max(100%, 44px); height: max(100%, 44px); transform: translate(-50%, -50%);", Html);
    }

    [Fact]
    public void FocusRing_IsThemed()
    {
        Assert.Contains(":where(button, a, [role=\"button\"], [role=\"menuitem\"], input, select, textarea, summary, [tabindex]):focus-visible {\n    outline: 1.5px solid var(--accent); outline-offset: 2px;", Html);
    }

    [Fact]
    public void AskCard_NumberedRows_KeyHints_CustomInTheCard()
    {
        var sel = Fn("renderSelect");
        Assert.Contains("block.className = 'prompt-block mux-ask';", sel);
        Assert.Contains("btn.innerHTML = '<span class=\"n\">' + (i + 1) + '</span><span class=\"t\"></span>';", sel);
        Assert.Contains("btn.querySelector('.t').textContent = choice;", sel);                 // option text is never HTML
        Assert.Contains("custom.className = 'mux-ask-link';", sel);
        Assert.Contains("keys.className = 'mux-ask-keys';", sel);
        // Keys act only inside the card, and only while it is the latest open prompt.
        Assert.Contains("const latest = [...output.querySelectorAll('.mux-ask:not(.answered)')].pop();", sel);
        Assert.Contains("if (/^[1-9]$/.test(e.key) && +e.key <= rows.length)", sel);
        Assert.Contains("else if (e.key === 'Escape' && cancelBail) { e.preventDefault(); cancelBail(); }", sel);
        // The engine protocol is unchanged: index, "=text", "1,3,=text", "cancel".
        Assert.Contains("sendRaw(String(i + 1));", sel);
        Assert.Contains("sendRaw(picked.length ? picked.join(',') + ',=' + v : '=' + v);", sel);
        Assert.Contains("cancelBail = () => { sendRaw('cancel'); done('cancelled'); };", sel);
        // The card never takes focus from a field the user is typing in, so a typed digit stays text.
        Assert.Contains("const typing = ae && (ae.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(ae.tagName));", sel);
        Assert.Contains("if (!typing) { try { block.focus({ preventScroll: true }); } catch (_) {} }", sel);
    }

    [Fact]
    public void Thinking_IsTheMuxGlyph_NotTheShimmerBar_AndRespectsReducedMotion()
    {
        Assert.DoesNotContain("@keyframes shimmer", Html);
        Assert.DoesNotContain("<div class=\"bar\"></div>", Html);
        Assert.Contains("const MUX_GLYPH = '<svg class=\"mux-glyph\" viewBox=\"0 0 24 24\"", Html);
        Assert.Contains("bar.innerHTML = MUX_GLYPH + `<span>", Fn("appendThinkingBar"));
        Assert.Contains("@media (prefers-reduced-motion: no-preference) {\n    .mux-glyph .n { animation: muxGlyphNode 1.2s", Html);
        Assert.Contains("@keyframes muxGlyphNode { 0%, 100% { opacity: .25; } 30% { opacity: 1; } 60% { opacity: .4; } }", Html);
    }

    [Fact]
    public void Masthead_GroupsIcons_AndUsesOneOverflowMenuOnPhones()
    {
        Assert.Contains("more.className = 'icon-btn mux-mast-more'; more.id = 'muxMastMore';", Html);
        Assert.Contains("var MOVE = ['nodeGraphBtn', 'reconnectBtn', 'clearScreenBtn', 'themeBtn', 'muxSettingsBtn'];", Html);
        Assert.Contains("var mq = window.matchMedia('(max-width: 640px)');", Html);
        Assert.Contains("sep.className = 'mux-mast-sep';", Html);
        Assert.Contains("menu.addEventListener('click', function(e){ if (e.target.closest('button')) setTimeout(close, 0); }, true);", Html);
        Assert.Contains(".mux-mast-menu .icon-btn { display: flex; align-items: center; justify-content: flex-start; gap: 12px; width: 100%; min-height: 44px;", Html);
    }

    [Fact]
    public void EmptyStates_HintKeys_OfferResume_AndExplainAClearedScreen()
    {
        Assert.Contains("<div class=\"mux-splash-keys\"><span><kbd>/</kbd> commands</span>", Html);
        Assert.Contains("id=\"muxSplashResume\" hidden", Html);
        Assert.Contains("note.className = 'mux-cleared';", Html);
        Assert.Contains("Screen cleared \\u00b7 history is kept in the session", Html);
    }

    [Fact]
    public void Transitions_NameTheirProperties()
    {
        Assert.DoesNotContain("transition: all", Html);
        Assert.Contains("transition: background-color .15s, color .15s, border-color .15s, opacity .15s; line-height: 1;", Html);   // .icon-btn
    }

    [Fact]
    public void TypeTokens_ReplaceTheOneOffSizes_AndIconsShareOneStroke()
    {
        Assert.Contains("--t-xs: calc(11px * var(--ui-font-scale, 1));", Html);
        Assert.Contains("--t-lg: calc(18px * var(--ui-font-scale, 1));", Html);
        Assert.DoesNotContain("calc(10px * var(--ui-font-scale, 1))", Html);
        Assert.DoesNotContain("calc(10.5px * var(--ui-font-scale, 1))", Html);
        Assert.DoesNotContain("calc(12.5px * var(--ui-font-scale, 1))", Html);
        Assert.DoesNotContain("stroke=\"currentColor\" stroke-width=\"2.5\"", Html);
        Assert.DoesNotContain("stroke=\"currentColor\" stroke-width=\"2.2\"", Html);
        Assert.DoesNotContain("<button class=\"sidebar-close\" id=\"sidebarClose\">\u00d7</button>", Html);
        Assert.DoesNotContain("aria-label=\"Hide sidebar\">\\u00ab</button>", Html);
    }
}
