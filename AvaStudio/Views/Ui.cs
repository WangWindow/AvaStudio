using AwAUI.Svg;
using AwAUI.UI;
using AvaStudio.Models;

namespace AvaStudio.Views;

/// <summary>通用的 AwAUI 描述节点。图标按钮始终提供可读的操作名称。</summary>
internal static class Ui
{
    internal static Icon Glyph(SvgDocument icon, int size = 18) => new(icon) { Size = $"{size}px" };

    internal static Text Label(string text, string style = "") => new(text) { Class = style };

    internal static Div Box(string style, params ReadOnlySpan<Node?> children) =>
        new() { Class = style, Children = new NodeList(children) };

    internal static Button Press(string name, string style, Action action, params ReadOnlySpan<Node?> children)
    {
        var button = new Button
        {
            Class = style,
            AriaLabel = name,
            OnClick = _ => action(),
            Children = new NodeList(children),
        };
        return button;
    }

    internal static Button Tool(SvgDocument icon, string name, Action action, string style = "", int size = 18)
    {
        var button = Press(name, "tool " + style, action, Glyph(icon, size));
        button.Attributes["title"] = name;
        return button;
    }

    internal static Button Command(SvgDocument icon, string name, Action action, string style = "") =>
        Press(name, "command " + style, action, Glyph(icon, 16), Label(name));

    internal static Div Artwork(string? path, bool video, string style = "", int size = 36, Ref<Element>? image = null)
    {
        var artwork = Box("artwork " + (video ? "film " : "disc ") + style,
            Glyph(video ? Symbols.Film : Symbols.Note, size));
        if (!string.IsNullOrEmpty(path))
        {
            // AwAUI 按文件路径合并异步解码请求，并在最后一个可见使用者离开后进入限额缓存。
            artwork.Children.Add(new Image
            {
                Source = ImageSource.FromFile(path),
                Class = "image-fill",
                Ref = image,
                Alt = "",
            });
        }

        return artwork;
    }

    internal static Div Artwork(MediaItem item, string style, int size = 32) =>
        Artwork(item.ArtworkPath, item.Kind == MediaItemKind.Video, style, size);
}

internal static class Symbols
{
    private static SvgDocument Lines(string contents) => SvgDocument.Parse(
        $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="1.7">{contents}</svg>""");

    internal static readonly SvgDocument Note = Lines("""<path d="M9 17V5l11-2v12M9 9l11-2"/><ellipse cx="6" cy="17.5" rx="3" ry="2.5"/><ellipse cx="17" cy="15.5" rx="3" ry="2.5"/>""");
    internal static readonly SvgDocument Film = Lines("""<rect x="3" y="3" width="18" height="18" rx="3"/><path d="M7 3v18M17 3v18M3 8h4m10 0h4M3 16h4m10 0h4M7 12h10"/>""");
    internal static readonly SvgDocument Queue = Lines("""<path d="M3.5 4.5v8l6-4zM13 6h8m-8 5h8M3 16h18M3 21h18"/>""");
    internal static readonly SvgDocument Playlist = Lines("""<rect x="4" y="6" width="14" height="15" rx="2"/><path d="M8 3h11q2 0 2 2v11M8 11h6m-6 5h5"/>""");
    internal static readonly SvgDocument Album = Lines("""<circle cx="12" cy="12" r="9"/><circle cx="12" cy="12" r="2"/><path d="M6 12a6 6 0 0 1 6-6m6 6a6 6 0 0 1-6 6"/>""");
    internal static readonly SvgDocument Previous = Lines("""<path d="M5 5v14M19 5 9 12l10 7z"/>""");
    internal static readonly SvgDocument Next = Lines("""<path d="M19 5v14M5 5l10 7-10 7z"/>""");
    internal static readonly SvgDocument Shuffle = Lines("""<path d="M3 6h2c6 0 6 12 12 12h4m-3-3 3 3-3 3M3 18h2c2 0 3-1 4-3m5-6c1-2 2-3 4-3h3m-3-3 3 3-3 3"/>""");
    internal static readonly SvgDocument Repeat = Lines("""<path d="m15 2 4 4-4 4M4 12V9a3 3 0 0 1 3-3h12M9 22l-4-4 4-4m11-2v3a3 3 0 0 1-3 3H5"/>""");
    internal static readonly SvgDocument RepeatOne = Lines("""<path d="m15 2 3 3-3 3M4 13V8a3 3 0 0 1 3-3h11M9 22l-3-3 3-3m11-5v5a3 3 0 0 1-3 3H6M11 10l2-1v6"/>""");
    internal static readonly SvgDocument Fullscreen = Lines("""<path d="M3 9V4h5m8 0h5v5M3 15v5h5m8 0h5v-5"/>""");
    internal static readonly SvgDocument Restore = Lines("""<path d="M8 4h12v12M4 8h12v12H4z"/>""");
    internal static readonly SvgDocument Mini = Lines("""<rect x="3" y="4" width="18" height="16" rx="2"/><rect x="12" y="12" width="6" height="5" rx="1"/>""");
}
