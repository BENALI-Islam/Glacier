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

    // Screen readers and UI automation walk every element, including the ones inside the icon templates.
    // That walk used to be able to take the app down, so it is a permanent regression test.
    [ShowcaseFact]
    public void WalkingTheAccessibilityTreeNeverCrashesTheApp()
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { WalkTree(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void WalkTree()
    {
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")!;
        var fixture = Path.Combine(output, "walk-fixture");
        var data = Path.Combine(output, "walk-data");
        foreach (var directory in new[] { fixture, data }) if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(Path.Combine(fixture, "Folder"));
        Photo(Path.Combine(fixture, "photo.png"), Color.Orange, Color.Blue, 64, 48, ImageFormat.Png);
        File.WriteAllText(Path.Combine(fixture, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(fixture, "report.pdf"), "x");
        var walkPath = Environment.GetEnvironmentVariable("GLACIER_WALK_PATH") ?? fixture;
        using var app = Application.Launch(Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!,
            $"\"{walkPath}\" --data-dir \"{data}\" --storage-root \"{fixture}\"");
        using var automation = new UIA3Automation();
        try
        {
            var window = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true).Result!;
            foreach (var view in new[] { "ViewIcons", "ViewList", "ViewColumns", "ViewGallery" })
            {
                Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId(view)), TimeSpan.FromSeconds(10), throwOnTimeout: true).Result!.AsButton().Invoke();
                // No settling pause: thumbnails are still arriving, which is exactly when a walk used to crash the app.
                for (var pass = 0; pass < 4; pass++)
                {
                    var count = window.FindAllDescendants().Length;
                    Assert.True(count > 20, "The tree should not be empty.");
                    // The same condition-based walk the functional audit uses (it reads every text element's name).
                    foreach (var text in window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)))
                    {
                        try { _ = text.Name; } catch (FlaUI.Core.Exceptions.PropertyNotSupportedException) { }
                    }
                    Assert.False(app.HasExited, $"The app exited while its accessibility tree was read in {view}.");
                }
            }
        }
        finally { try { if (!app.HasExited) app.Kill(); } catch (Exception) { } }
    }

    // Reproduces a user session: the real folder, the real (unisolated) index, a real mouse click, and
    // how long the selection survives.
    [ShowcaseFact]
    public void ClickingAnItemSelectsItAndTheSelectionSurvives()
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { ClickProbe(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void ClickProbe()
    {
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")!;
        var data = Path.Combine(output, "click-data");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        var folder = Environment.GetEnvironmentVariable("GLACIER_WALK_PATH") ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        using var app = Application.Launch(Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!,
            $"\"{folder}\" --data-dir \"{data}\" --no-elevation");
        using var automation = new UIA3Automation();
        var log = new List<string>();
        try
        {
            var window = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true).Result!;
            window.SetForeground();
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            AutomationElement? Find(string id) => window.FindFirstDescendant(cf => cf.ByAutomationId(id));
            foreach (var (button, listId, name) in new[]
            {
                ("ViewList", "FileListView", "list"), ("ViewIcons", "IconGridView", "icons"),
                ("ViewColumns", "ColumnListView", "columns"), ("ViewGallery", "GalleryListView", "gallery")
            })
            {
                Retry.WhileNull(() => Find(button), TimeSpan.FromSeconds(15), throwOnTimeout: true).Result!.AsButton().Invoke();
                Thread.Sleep(2000);
                var list = Find(listId)!;
                var items = list.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem));
                var target = items.FirstOrDefault(item => !item.IsOffscreen && item.BoundingRectangle.Height > 8);
                if (target is null) { log.Add($"{name}: no visible item"); continue; }
                // A real mouse click on the item's centre, then on a second item.
                target.Click();
                Thread.Sleep(500);
                int Selected() => list.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                    .Count(item => item.Patterns.SelectionItem.IsSupported && item.Patterns.SelectionItem.Pattern.IsSelected.ValueOrDefault);
                log.Add($"{name}: clicked '{target.Name.Trim()}' -> selected items = {Selected()}; status = '{Find("FileStatus")?.Name}'");
                Assert.True(Selected() == 1, $"A mouse click did not select the item in the {name} view (the draggable item content used to swallow it).");
                using (var shot = Capture.Element(window)) shot.ToFile(Path.Combine(output, $"click-{name}.png"));
                if (name == "icons")
                {
                    // Tag the selected item red through the toolbar's Tags menu and capture how it looks.
                    var tags = window.FindFirstDescendant(cf => cf.ByName("Tags"));
                    if (tags is not null)
                    {
                        if (tags.Patterns.ExpandCollapse.IsSupported) tags.Patterns.ExpandCollapse.Pattern.Expand(); else tags.Click();
                        Thread.Sleep(500);
                        var red = automation.GetDesktop().FindFirstDescendant(cf => cf.ByName("Red").And(cf.ByControlType(ControlType.MenuItem)));
                        log.Add(red is null ? "tags: Red menu item not found" : "tags: Red menu item found");
                        if (red is not null) { red.Patterns.Invoke.Pattern.Invoke(); Thread.Sleep(700); }
                        using var tagged = Capture.Element(window);
                        tagged.ToFile(Path.Combine(output, "tagged-icons.png"));
                    }
                }
                var second = items.Where(item => !item.IsOffscreen && item.BoundingRectangle.Height > 8).Skip(2).FirstOrDefault();
                if (second is not null)
                {
                    second.Click();
                    Thread.Sleep(500);
                    log.Add($"{name}: clicked a second item -> selected items = {Selected()}");
                }
            }
            using var capture = Capture.Element(window);
            capture.ToFile(Path.Combine(output, "click-probe.png"));
        }
        finally
        {
            File.WriteAllLines(Path.Combine(output, "click-probe.txt"), log);
            try { if (!app.HasExited) app.Kill(); } catch (Exception) { }
        }
    }

    // Captures the status banner (warning, error, info) in both themes for visual review.
    [ShowcaseFact]
    public void CapturesTheStatusBanners()
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { BannerShots(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void BannerShots()
    {
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")!;
        foreach (var kind in new[] { "warning", "error", "info" })
        {
            var data = Path.Combine(output, "banner-data-" + kind);
            if (Directory.Exists(data)) Directory.Delete(data, true);
            Environment.SetEnvironmentVariable("GLACIER_DEMO_NOTICE", kind);
            using var app = Application.Launch(Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!,
                $"\"{Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)}\" --data-dir \"{data}\" --no-elevation");
            using var automation = new UIA3Automation();
            try
            {
                var window = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true).Result!;
                window.SetForeground();
                window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
                window.Patterns.Transform.Pattern.Resize(1100, 720);
                foreach (var theme in new[] { "Light", "Dark" })
                {
                    Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("AppearanceMenu")), TimeSpan.FromSeconds(10), throwOnTimeout: true).Result!.AsButton().Invoke();
                    Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("Theme" + theme)), TimeSpan.FromSeconds(5), throwOnTimeout: true).Result!.Patterns.Invoke.Pattern.Invoke();
                    Thread.Sleep(1200);
                    using var capture = Capture.Element(window);
                    capture.ToFile(Path.Combine(output, $"banner-{kind}-{theme.ToLowerInvariant()}.png"));
                }
            }
            finally { try { if (!app.HasExited) app.Kill(); } catch (Exception) { } }
        }
        Environment.SetEnvironmentVariable("GLACIER_DEMO_NOTICE", null);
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
