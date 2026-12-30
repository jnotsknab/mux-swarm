using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// Gets Puppet screenshots to the model as real images. Puppet tools return a content list (text + an image
/// <see cref="DataContent"/>); OpenAI-compatible chat APIs accept images only in user messages and would send a tool
/// result's image as JSON text. So for each such tool result this client keeps the text in the tool message and puts
/// the image in a user message right after it. Only the newest <see cref="KeepImages"/> screenshots are sent; older ones
/// become a fixed note. Messages without a Puppet image pass through untouched.
/// </summary>
internal sealed class PuppetImageClient(IChatClient inner) : DelegatingChatClient(inner)
{
    /// <summary>How many of the latest screenshots are sent as images.</summary>
    internal const int KeepImages = 3;

    /// <summary>Text that replaces a screenshot that is no longer sent.</summary>
    internal const string DroppedNote = "[older Puppet screenshot omitted]";

    /// <summary>AdditionalProperties key that marks an image as a Puppet screenshot.</summary>
    internal const string Marker = "mux.puppet";

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(Rewrite(messages), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(Rewrite(messages), options, cancellationToken);

    /// <summary>A screenshot for a Puppet tool result.</summary>
    internal static DataContent Screenshot(byte[] image, string mediaType)
        => new(image, mediaType) { AdditionalProperties = new() { [Marker] = true } };

    private static bool IsShot(AIContent c) => c is DataContent d && d.AdditionalProperties?.ContainsKey(Marker) == true;

    private static IList<AIContent>? Parts(AIContent c) => c switch
    {
        FunctionResultContent { Result: IList<AIContent> parts } when parts.Any(IsShot) => parts,
        // A saved session (resume, /setmodel, specialist rebuild) comes back from JSON with the content list as a
        // JsonElement array: rebuild it, or every screenshot would go out as base64 text with no image cap.
        FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.Array } el } when el.GetRawText().Contains(Marker, StringComparison.Ordinal)
            => FromJson(el) is { } restored && restored.Any(IsShot) ? restored : null,
        _ => null,
    };

    private static List<AIContent>? FromJson(JsonElement array)
    {
        try { return array.EnumerateArray().Select(e => e.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions)!).ToList(); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }

    /// <summary>The outgoing message list with Puppet images moved out of tool results (the same list when none).</summary>
    internal static IEnumerable<ChatMessage> Rewrite(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        int total = 0;
        foreach (var m in list)
            if (m.Role == ChatRole.Tool)
                foreach (var c in m.Contents)
                    if (Parts(c) is { } p) total += p.Count(IsShot);
        if (total == 0) return list;

        var output = new List<ChatMessage>(list.Count + KeepImages);
        int seen = 0;
        foreach (var m in list)
        {
            if (m.Role != ChatRole.Tool || !m.Contents.Any(c => Parts(c) is not null))
            {
                output.Add(m);
                continue;
            }
            var contents = new List<AIContent>(m.Contents.Count);
            var images = new List<AIContent>();
            foreach (var c in m.Contents)
            {
                if (c is FunctionResultContent fr && Parts(c) is { } parts)
                {
                    var text = new List<string>();
                    foreach (var p in parts)
                    {
                        if (p is TextContent t) text.Add(t.Text);
                        else if (IsShot(p))
                        {
                            seen++;
                            if (seen > total - KeepImages)
                            {
                                images.Add(new TextContent($"Screenshot from the {fr.CallId} call:"));
                                images.Add(new DataContent(((DataContent)p).Data, ((DataContent)p).MediaType));
                            }
                            else text.Add(DroppedNote);
                        }
                    }
                    contents.Add(new FunctionResultContent(fr.CallId, string.Join("\n", text)));
                }
                else contents.Add(c);
            }
            output.Add(new ChatMessage(ChatRole.Tool, contents) { AuthorName = m.AuthorName, MessageId = m.MessageId });
            if (images.Count > 0) output.Add(new ChatMessage(ChatRole.User, images));
        }
        return output;
    }
}
