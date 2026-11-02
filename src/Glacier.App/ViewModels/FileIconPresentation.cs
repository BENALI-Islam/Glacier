namespace Glacier.App.ViewModels;

// Original document artwork follows the macOS convention of a common document
// silhouette with a recognizable type mark. No Apple artwork is redistributed.
public sealed record FileIconPresentation(string Glyph, string Color, string Label)
{
    public static FileIconPresentation For(string name)
    {
        var extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        var label = extension.Length is > 0 and <= 5 ? extension.ToUpperInvariant() : "FILE";
        return extension switch
        {
            "png" or "jpg" or "jpeg" or "gif" or "bmp" or "webp" or "heic" or "tif" or "tiff" or "svg" or "ico" or "raw" => new("\uEB9F", "#327BAA", label),
            "mp4" or "mov" or "mkv" or "avi" or "wmv" or "webm" or "m4v" => new("\uE714", "#7854B8", label),
            "mp3" or "wav" or "flac" or "aac" or "m4a" or "ogg" or "aiff" or "wma" => new("\uE8D6", "#C13C70", label),
            "pdf" => new("\uEA90", "#C23F48", label),
            "zip" or "7z" or "rar" or "tar" or "gz" or "bz2" or "xz" => new("\uF012", "#87623E", label),
            "xls" or "xlsx" or "csv" or "ods" or "numbers" => new("\uE9F9", "#287D57", label),
            "ppt" or "pptx" or "key" or "odp" => new("\uE8F9", "#BD632C", label),
            "doc" or "docx" or "rtf" or "odt" or "pages" => new("\uE8A5", "#2F72B7", label),
            "cs" or "js" or "ts" or "tsx" or "jsx" or "py" or "rs" or "go" or "java" or "c" or "cpp" or "h" or "html" or "css" or "json" or "xml" or "yaml" or "yml" or "xaml" or "ps1" or "sh" => new("\uE943", "#6A5AB4", label),
            "exe" or "msi" or "msix" or "appx" or "dll" => new("\uE71D", "#55728F", label),
            "lnk" or "url" => new("\uE71B", "#327BAA", label),
            "ttf" or "otf" or "woff" or "woff2" => new("\uE8D2", "#6A5AB4", label),
            "txt" or "md" or "log" => new("\uE8A4", "#55728F", label),
            _ => new("\uE7C3", "#66788D", label)
        };
    }
}
