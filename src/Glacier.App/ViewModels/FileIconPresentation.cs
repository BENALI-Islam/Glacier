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
            "png" or "jpg" or "jpeg" or "gif" or "bmp" or "webp" or "heic" or "tif" or "tiff" or "svg" or "ico" or "raw" => new("", "#32ADE6", label),
            "mp4" or "mov" or "mkv" or "avi" or "wmv" or "webm" or "m4v" => new("", "#AF52DE", label),
            "mp3" or "wav" or "flac" or "aac" or "m4a" or "ogg" or "aiff" or "wma" => new("", "#FF375F", label),
            "pdf" => new("", "#FF453A", label),
            "zip" or "7z" or "rar" or "tar" or "gz" or "bz2" or "xz" => new("", "#A2845E", label),
            "xls" or "xlsx" or "csv" or "ods" or "numbers" => new("", "#30B94D", label),
            "ppt" or "pptx" or "key" or "odp" => new("", "#FF9F0A", label),
            "doc" or "docx" or "rtf" or "odt" or "pages" => new("", "#0A84FF", label),
            "cs" or "js" or "ts" or "tsx" or "jsx" or "py" or "rs" or "go" or "java" or "c" or "cpp" or "h" or "html" or "css" or "json" or "xml" or "yaml" or "yml" or "xaml" or "ps1" or "sh" => new("", "#5E5CE6", label),
            "exe" or "msi" or "msix" or "appx" or "dll" => new("", "#6E7B8B", label),
            "lnk" or "url" => new("", "#0A84FF", label),
            "ttf" or "otf" or "woff" or "woff2" => new("", "#BF5AF2", label),
            "txt" or "md" or "log" => new("", "#7C8794", label),
            _ => new("", "#8E8E93", label)
        };
    }
}
