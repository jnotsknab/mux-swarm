using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MuxSwarm.Engine;

/// <summary>
/// Delegating chat client that round-trips assistant <see cref="TextReasoningContent"/> back onto the
/// OpenAI Chat Completions wire as <c>messages[i].reasoning_content</c>.
///
/// Microsoft.Extensions.AI.OpenAI 10.5.0 reads <c>reasoning_content</c> from responses into
/// <see cref="TextReasoningContent"/> (dotnet/extensions#7295) but silently drops it in
/// <c>OpenAIChatClient.ToOpenAIChatMessages</c> on subsequent turns (open upstream bug
/// dotnet/extensions#7525). Interleaved-thinking OpenAI-compatible models (Qwen4, DeepSeek, Kimi,
/// GLM, MiniMax) rely on receiving prior <c>reasoning_content</c> across tool calls and either reject
/// turn 2 with HTTP 400 or silently degrade into reasoning-free tool loops when it is omitted.
///
/// Contract:
///  - Sits innermost (closest to <c>OpenAIChatClient</c>, after <see cref="EmptyContentSanitizerClient"/>)
///    so sanitized assistant turns are converted to <see cref="AssistantChatMessage"/> with
///    <c>$.reasoning_content</c> attached via <see cref="JsonPatch"/>, hitting OpenAIChatClient's
///    <c>input.RawRepresentation is OpenAI.Chat.ChatMessage</c> pass-through.
///  - Zero-allocation pass-through when no assistant message carries non-empty
///    <see cref="TextReasoningContent"/> (e.g. non-reasoning models and standard OpenAI endpoints that
///    never emit <c>reasoning_content</c>).
///  - Never mutates caller messages in place.
///  - Proactively skips Claude models (which use signed thinking blocks on /v1/messages rather than
///    unsigned <c>reasoning_content</c> on /v1/chat/completions) and reactively retries without
///    <c>reasoning_content</c> (latching per endpoint+model) if a strict gateway rejects the field
///    with HTTP 400/422.
/// </summary>
public sealed class ReasoningContentReplayClient : DelegatingChatClient
{
    private static readonly ConcurrentDictionary<string, byte> _disabled = new(StringComparer.Ordinal);
    private static readonly IDictionary<string, object?> EmptyArguments = new Dictionary<string, object?>();
    private static readonly Regex InvalidNameCharsRegex = new("[^a-zA-Z0-9_-]", RegexOptions.Compiled);

    private readonly string _modelId;
    private readonly string _latchKey;

    public ReasoningContentReplayClient(IChatClient inner, string modelId, string? endpoint = null) : base(inner)
    {
        _modelId = modelId ?? string.Empty;
        _latchKey = string.IsNullOrEmpty(endpoint) ? _modelId : $"{endpoint}|{_modelId}";
    }

    /// <summary>True once this endpoint+model has rejected replayed reasoning_content.</summary>
    public static bool IsDisabled(string modelId, string? endpoint = null)
    {
        string key = string.IsNullOrEmpty(endpoint) ? (modelId ?? string.Empty) : $"{endpoint}|{modelId}";
        return !string.IsNullOrEmpty(key) && _disabled.ContainsKey(key);
    }

    internal static void ResetDisabledForTests() => _disabled.Clear();

    private static bool KnownToRejectReasoningContent(string modelId) =>
        modelId.Contains("claude", StringComparison.OrdinalIgnoreCase);

    private bool ShouldSkip() =>
        KnownToRejectReasoningContent(_modelId) ||
        (!string.IsNullOrEmpty(_latchKey) && _disabled.ContainsKey(_latchKey));

    private static string? SanitizeAuthorName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : InvalidNameCharsRegex.Replace(name, "_");

    private static string? ExtractReasoningText(ChatMessage msg)
    {
        if (msg.Role != ChatRole.Assistant || msg.RawRepresentation is OpenAI.Chat.ChatMessage)
            return null;

        StringBuilder? sb = null;
        string? single = null;
        foreach (var content in msg.Contents)
        {
            if (content is TextReasoningContent rc && !string.IsNullOrEmpty(rc.Text))
            {
                if (sb is not null)
                {
                    sb.Append(rc.Text);
                }
                else if (single is not null)
                {
                    sb = new StringBuilder(single.Length + rc.Text.Length);
                    sb.Append(single);
                    sb.Append(rc.Text);
                    single = null;
                }
                else
                {
                    single = rc.Text;
                }
            }
        }
        return sb?.ToString() ?? single;
    }

    /// <summary>
    /// Reconstructs an <see cref="AssistantChatMessage"/> matching OpenAIChatClient.ToOpenAIChatMessages
    /// and attaches <c>$.reasoning_content</c> via <see cref="JsonPatch"/>. Returns null if the message
    /// contains an unsupported content type so the caller falls back to OpenAIChatClient's default path.
    /// </summary>
    internal static AssistantChatMessage? BuildNativeAssistantMessage(ChatMessage input, string reasoningText)
    {
        List<ChatMessageContentPart>? contentParts = null;
        List<ChatToolCall>? toolCalls = null;
        string? refusal = null;

        foreach (var content in input.Contents)
        {
            switch (content)
            {
                case TextReasoningContent:
                    break;

                case ErrorContent ec when ec.ErrorCode == nameof(AssistantChatMessage.Refusal):
                    refusal = ec.Message;
                    break;

                case FunctionCallContent fc:
                    var args = fc.Arguments ?? EmptyArguments;
                    var argsBytes = JsonSerializer.SerializeToUtf8Bytes(
                        args, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)));
                    (toolCalls ??= []).Add(
                        ChatToolCall.CreateFunctionToolCall(fc.CallId, fc.Name, BinaryData.FromBytes(argsBytes)));
                    break;

                case AIContent when content.RawRepresentation is ChatMessageContentPart rawPart:
                    (contentParts ??= []).Add(rawPart);
                    break;

                case TextContent tc:
                    (contentParts ??= []).Add(ChatMessageContentPart.CreateTextPart(tc.Text));
                    break;

                default:
                    // Leave messages with non-text/non-tool assistant content (e.g. audio/file parts)
                    // to OpenAIChatClient's native converter rather than risking data loss.
                    return null;
            }
        }

        AssistantChatMessage message;
        if (contentParts is not null)
        {
            message = new AssistantChatMessage(contentParts);
            if (toolCalls is not null)
            {
                foreach (var toolCall in toolCalls)
                    message.ToolCalls.Add(toolCall);
            }
        }
        else
        {
            message = toolCalls is not null
                ? new AssistantChatMessage(toolCalls)
                : new AssistantChatMessage(ChatMessageContentPart.CreateTextPart(string.Empty));
        }

        message.ParticipantName = SanitizeAuthorName(input.AuthorName);
        message.Refusal = refusal;

#pragma warning disable SCME0001 // JsonPatch is experimental in System.ClientModel
        message.Patch.Set("$.reasoning_content"u8, reasoningText);
#pragma warning restore SCME0001

        return message;
    }

    private (IEnumerable<ChatMessage> send, IEnumerable<ChatMessage>? fallback, bool injected) Prepare(
        IEnumerable<ChatMessage> messages)
    {
        if (ShouldSkip())
            return (messages, null, false);

        // Materialize only if at least one assistant message actually has TextReasoningContent.
        List<ChatMessage>? original = null;
        List<ChatMessage>? rebuilt = null;
        int index = 0;

        foreach (var msg in messages)
        {
            string? reasoning = ExtractReasoningText(msg);
            AssistantChatMessage? native = reasoning is not null ? BuildNativeAssistantMessage(msg, reasoning) : null;

            if (native is not null)
            {
                if (rebuilt is null)
                {
                    original = new List<ChatMessage>();
                    rebuilt = new List<ChatMessage>();
                    int j = 0;
                    foreach (var prev in messages)
                    {
                        if (j >= index) break;
                        original.Add(prev);
                        rebuilt.Add(prev);
                        j++;
                    }
                }

                original!.Add(msg);
                rebuilt.Add(new ChatMessage(msg.Role, msg.Contents)
                {
                    AuthorName = msg.AuthorName,
                    MessageId = msg.MessageId,
                    AdditionalProperties = msg.AdditionalProperties,
                    RawRepresentation = native,
                });
            }
            else if (rebuilt is not null)
            {
                original!.Add(msg);
                rebuilt.Add(msg);
            }

            index++;
        }

        return rebuilt is not null
            ? (rebuilt, original, true)
            : (messages, null, false);
    }

    internal static bool ShouldFallBack(Exception ex)
    {
        if (ex is OperationCanceledException)
            return false;

        bool sawRejectStatus = false;
        bool sawFieldRejection = false;

        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException)
                return false;

            int? status = GetHttpStatus(e);
            if (status is 400 or 422)
                sawRejectStatus = true;

            var m = e.Message;
            if (!string.IsNullOrEmpty(m))
            {
                if (m.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("unrecognized key", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("unrecognized field", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("extra inputs are not permitted", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("extra_forbidden", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("unknown field", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("unknown property", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("additional properties", StringComparison.OrdinalIgnoreCase))
                {
                    sawFieldRejection = true;
                }
            }
        }

        // Require BOTH a client-rejection status (400/422) and a field-rejection message (or an
        // explicit reasoning_content mention) so unrelated 400s like context-window overflow never
        // disable replay.
        return sawFieldRejection && (sawRejectStatus || MentionsReasoningContent(ex));
    }

    private static bool MentionsReasoningContent(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.Message?.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        return false;
    }

    private static int? GetHttpStatus(Exception e)
    {
        if (e is System.Net.Http.HttpRequestException hre && hre.StatusCode is { } sc)
            return (int)sc;
        var statusProp = e.GetType().GetProperty("Status", typeof(int));
        if (statusProp is not null && statusProp.GetValue(e) is int s)
            return s;
        return null;
    }

    private void MarkDisabled()
    {
        if (!string.IsNullOrEmpty(_latchKey))
            _disabled.TryAdd(_latchKey, 1);
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (send, fallback, injected) = Prepare(messages);
        try
        {
            return await base.GetResponseAsync(send, options, cancellationToken);
        }
        catch (Exception ex) when (injected && fallback is not null && ShouldFallBack(ex))
        {
            MarkDisabled();
            return await base.GetResponseAsync(fallback, options, cancellationToken);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (send, fallback, injected) = Prepare(messages);

        // Buffer the first stream pull so a rejection surfaces before any partial chunk is yielded.
        IAsyncEnumerator<ChatResponseUpdate>? e = null;
        bool haveFirst = false;
        try
        {
            e = base.GetStreamingResponseAsync(send, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                haveFirst = await e.MoveNextAsync();
            }
            catch (Exception ex) when (injected && fallback is not null && ShouldFallBack(ex))
            {
                MarkDisabled();
                if (e is not null) { await e.DisposeAsync(); e = null; }
                e = base.GetStreamingResponseAsync(fallback, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                haveFirst = await e.MoveNextAsync();
            }

            while (haveFirst)
            {
                yield return e.Current;
                haveFirst = await e.MoveNextAsync();
            }
        }
        finally
        {
            if (e is not null) await e.DisposeAsync();
        }
    }
}
