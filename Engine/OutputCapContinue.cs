namespace MuxSwarm.Engine;

/// <summary>
/// What the agent loop does when a model pass ends because it hit the output token cap
/// (<c>finish_reason = length</c>). A plain "continue" resumes long prose fine, but when the model was in
/// the middle of writing a tool call (typically a large file write) the cut-off call is discarded and never
/// runs: re-sending "continue" just makes the model try the same oversized call again. The nudge therefore
/// says what happened, and repeated cut-offs that produce nothing end the retries early.
/// </summary>
internal static class OutputCapContinue
{
    /// <summary>Cut-off passes in a row that produced nothing, after which the loop stops retrying.</summary>
    internal const int MaxConsecutiveEmptyCutoffs = 2;

    /// <summary>The message sent to the model to resume after an output-cap cut-off.</summary>
    internal const string Nudge =
        "continue\n\n[Your previous response hit the output token limit and was cut off. If you were writing a tool " +
        "call (for example a large file write), it was NOT executed. Resend it in smaller pieces: write the first part " +
        "of the file, then add the rest with Filesystem_write_file append=true or with edits.]";

    /// <summary>
    /// Whether to auto-continue after a cut-off pass. <paramref name="producedOutput"/> is true when the pass
    /// streamed visible text or completed a tool call; <paramref name="emptyCutoffsInARow"/> counts the cut-off
    /// passes in a row (including this one) that produced nothing.
    /// </summary>
    internal static bool ShouldContinue(int autoContinues, int maxAutoContinues, bool producedOutput, int emptyCutoffsInARow)
    {
        if (autoContinues >= maxAutoContinues) return false;
        if (!producedOutput && emptyCutoffsInARow >= MaxConsecutiveEmptyCutoffs) return false;
        return true;
    }
}
