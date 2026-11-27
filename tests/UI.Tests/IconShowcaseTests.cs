using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using Application = FlaUI.Core.Application;

namespace Glacier.UI.Tests;

// Renders a folder of many file types, including real photos, in Icons and List views in both themes
// and saves screenshots for visual review. Opt in with GLACIER_ICON_SHOWCASE=1.
public sealed class ShowcaseFactAttribute : FactAttribute
{
    public ShowcaseFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_ICON_SHOWCASE") != "1")
            Skip = "Set GLACIER_ICON_SHOWCASE=1 on an idle interactive desktop.";
    }
}

public sealed class IconShowcaseTests
{
    [ShowcaseFact]
    public void CapturesTheFileIconGallery()
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { Run(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void Photo(string path, Color from, Color to, int width, int height, ImageFormat format)
    {
        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            using var sky = new LinearGradientBrush(new Rectangle(0, 0, width, height), from, to, 90f);
            graphics.FillRectangle(sky, 0, 0, width, height);
            using var sun = new SolidBrush(Color.FromArgb(230, 255, 224, 140));
            graphics.FillEllipse(sun, width * 0.62f, height * 0.18f, height * 0.28f, height * 0.28f);
            using var hill = new SolidBrush(Color.FromArgb(255, 36, 92, 70));
            graphics.FillPolygon(hill, new Point[] { new(0, height), new(width / 3, (int)(height * 0.55)), new(width * 2 / 3, height) });
        }
        bitmap.Save(path, format);
    }

    private void Run()
    {
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")!;
        Directory.CreateDirectory(output);
        var fixture = Path.Combine(output, "icon-fixture");
        var data = Path.Combine(output, "icon-data");
        foreach (var directory in new[] { fixture, data }) if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(Path.Combine(fixture, "Projects"));
        Directory.CreateDirectory(Path.Combine(fixture, "Documents"));
        Photo(Path.Combine(fixture, "Mountain sunrise.jpg"), Color.FromArgb(255, 255, 150, 90), Color.FromArgb(255, 70, 110, 200), 640, 420, ImageFormat.Jpeg);
        Photo(Path.Combine(fixture, "Portrait.png"), Color.FromArgb(255, 120, 190, 240), Color.FromArgb(255, 30, 60, 140), 420, 600, ImageFormat.Png);
        Photo(Path.Combine(fixture, "Screenshot.png"), Color.FromArgb(255, 40, 40, 60), Color.FromArgb(255, 130, 90, 200), 800, 450, ImageFormat.Png);
        foreach (var name in new[]
        {
            "Quarterly report.pdf", "Budget 2026.xlsx", "Launch deck.pptx", "Cover letter.docx", "Notes.txt", "README.md",
            "Program.cs", "settings.json", "Soundtrack.mp3", "Holiday clip.mp4", "Backup.zip", "Setup.exe", "Inter.ttf", "mystery.xyz"
        })
            File.WriteAllText(Path.Combine(fixture, name), "sample");

        using var app = Application.Launch(Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!,
            $"\"{Environment.GetEnvironmentVariable("GLACIER_SHOWCASE_PATH") ?? fixture}\" --data-dir \"{data}\" --storage-root \"{fixture}\"");
        using var automation = new UIA3Automation();
        try
        {
            var window = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)).Result!;
            window.SetForeground();
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            AutomationElement Find(string id) => Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId(id)),
                TimeSpan.FromSeconds(5), throwOnTimeout: true).Result!;
            foreach (var theme in new[] { "Light", "Dark" })
            {
                Find("AppearanceMenu").AsButton().Invoke();
                Find("Theme" + theme).Patterns.Invoke.Pattern.Invoke();
                foreach (var (button, name) in new[] { ("ViewIcons", "icons"), ("ViewList", "list"), ("ViewGallery", "gallery") })
                {
                    Find(button).AsButton().Invoke();
                    Thread.Sleep(2500); // thumbnails load a moment after the tiles appear
                    using var capture = Capture.Element(window);
                    capture.ToFile(Path.Combine(output, $"showcase-{name}-{theme.ToLowerInvariant()}.png"));
                }
            }
            Find("ViewIcons").AsButton().Invoke();
            Find("IconSizeSlider").Patterns.RangeValue.Pattern.SetValue(144);
            Thread.Sleep(1500);
            using (var capture = Capture.Element(window)) capture.ToFile(Path.Combine(output, "showcase-icons-large.png"));
        }
        finally { try { if (!app.HasExited) app.Kill(); } catch (Exception) { } }
    }
}
