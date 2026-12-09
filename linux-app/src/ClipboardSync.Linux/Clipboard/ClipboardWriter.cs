using ClipboardSync.Linux.Models;

namespace ClipboardSync.Linux.Clipboard;

public sealed class ClipboardWriter
{
    /// <summary>Monolith's clipboard, when present: phone items go through it instead of xclip, and land at once.</summary>
    public MonolithClipboardBridge? Monolith { get; set; }

    public async Task<bool> ApplyRemoteAsync(ClipboardEvent clipboardEvent, byte[]? imageBytes)
    {
        try
        {
            if (Monolith is { IsActive: true } monolith)
            {
                return await ApplyThroughMonolithAsync(monolith, clipboardEvent, imageBytes);
            }

            switch (clipboardEvent.ContentType)
            {
                case ContentType.TEXT:
                case ContentType.URL:
                    if (string.IsNullOrWhiteSpace(clipboardEvent.TextPayload))
                    {
                        return false;
                    }

                    if (WaylandClipboard.LooksLikeBinaryText(clipboardEvent.TextPayload))
                    {
                        return false;
                    }

                    await WaylandClipboard.SetTextAsync(clipboardEvent.TextPayload);
                    return true;

                case ContentType.IMAGE:
                    if (imageBytes is null || imageBytes.Length == 0 || !PngUtil.LooksLikePng(imageBytes))
                    {
                        return false;
                    }

                    await WaylandClipboard.SetPngAsync(imageBytes);
                    return true;

                default:
                    return false;
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(exception);
            LogApplyError(exception);
            return false;
        }
    }

    private static async Task<bool> ApplyThroughMonolithAsync(MonolithClipboardBridge monolith,
        ClipboardEvent clipboardEvent, byte[]? imageBytes)
    {
        switch (clipboardEvent.ContentType)
        {
            case ContentType.TEXT or ContentType.URL
                when !string.IsNullOrWhiteSpace(clipboardEvent.TextPayload) &&
                     !WaylandClipboard.LooksLikeBinaryText(clipboardEvent.TextPayload):
                await monolith.SetContentAsync(new Dictionary<string, byte[]>
                {
                    ["text/plain;charset=utf-8"] = System.Text.Encoding.UTF8.GetBytes(clipboardEvent.TextPayload),
                }, "phone");
                return true;
            case ContentType.IMAGE when imageBytes is { Length: > 0 } && PngUtil.LooksLikePng(imageBytes):
                await monolith.SetContentAsync(new Dictionary<string, byte[]> { ["image/png"] = imageBytes }, "phone");
                return true;
            default:
                return false;
        }
    }

    private static void LogApplyError(Exception exception)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClipboardSync",
                    "logs",
                    "clipboard-apply-errors.log"),
                $"{DateTimeOffset.UtcNow:O} {exception}\n");
        }
        catch
        {
            // ignored
        }
    }
}
