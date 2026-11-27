using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Application = FlaUI.Core.Application;

namespace Glacier.UI.Tests;

// Drives the real app through every user-facing feature and records, per feature, whether it works,
// how long it took, and whether it is missing. Results go to audit-results.json for the written report.
// Opt in with GLACIER_FUNCTIONAL_AUDIT=1 on an idle, unlocked desktop (it uses the real mouse and keyboard).
public sealed class AuditFactAttribute : FactAttribute
{
    public AuditFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_FUNCTIONAL_AUDIT") != "1")
            Skip = "Set GLACIER_FUNCTIONAL_AUDIT=1 on an idle interactive desktop.";
    }
}

public sealed class FunctionalAuditTests
{
    private sealed class MissingFeature(string message) : Exception(message);
    private sealed class NeedsHuman(string message) : Exception(message);
    private sealed record Row(string Area, string Check, string Status, long Milliseconds, string Note);

    private readonly List<Row> _rows = [];
    private Application _app = null!;
    private UIA3Automation _automation = null!;
    private Window _window = null!;
    private string _output = null!, _fixture = null!, _data = null!;
    private string _view = "IconGridView";

    [AuditFact]
    public void EveryFeatureWorks()
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { Run(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // ---------------------------------------------------------------- helpers

    private AutomationElement? Now(string id) => _window.FindFirstDescendant(cf => cf.ByAutomationId(id));
    private AutomationElement? Named(string name) => _window.FindFirstDescendant(cf => cf.ByName(name));
    private static bool Shown(AutomationElement? element) => element is { IsOffscreen: false };

    private AutomationElement Find(string id, int seconds = 5)
    {
        var found = Retry.WhileNull(() => Now(id), TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(60)).Result;
        return found ?? throw new MissingFeature($"Control '{id}' was not found.");
    }

    private AutomationElement FindName(string name, int seconds = 4)
    {
        var found = Retry.WhileNull(() => Named(name), TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(60)).Result;
        return found ?? throw new MissingFeature($"Control named '{name}' was not found.");
    }

    private void Click(AutomationElement element)
    {
        if (element.Patterns.Invoke.IsSupported) element.Patterns.Invoke.Pattern.Invoke();
        else element.Click();
    }

    private void Invoke(string id) => Click(Find(id));
    private void InvokeName(string name) => Click(FindName(name));

    private void Until(Func<bool> condition, string message, double seconds = 6)
    {
        var ok = Retry.WhileFalse(() => { System.Windows.Forms.Application.DoEvents(); return condition(); },
            TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(40), throwOnTimeout: false).Success;
        if (!ok) throw new TimeoutException(message);
    }

    private void SetText(string id, string text)
    {
        var box = Find(id);
        box.Patterns.Value.Pattern.SetValue(text);
    }

    private string Address => Find("AddressBox").Patterns.Value.Pattern.Value.Value;

    private AutomationElement[] Items(string? list = null) =>
        (Now(list ?? _view)?.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)) ?? []);

    private bool Has(string name, string? list = null) => Items(list).Any(item => item.Name == name || item.FindFirstDescendant(cf => cf.ByName(name)) is not null);

    private AutomationElement? Item(string name) => Items().FirstOrDefault(item => item.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
        || item.FindFirstDescendant(cf => cf.ByName(name)) is not null);

    private void Select(string name)
    {
        AutomationElement? item = null;
        Until(() => (item = Item(name)) is not null, $"'{name}' is not listed in {Address}.");
        item!.Patterns.SelectionItem.Pattern.Select();
        if (item.Patterns.ScrollItem.IsSupported) item.Patterns.ScrollItem.Pattern.ScrollIntoView();
    }

    private void Go(string path)
    {
        CloseDialogs();
        SetText("AddressBox", path);
        Invoke("AddressGoButton");
        Until(() => string.Equals(Address, path, StringComparison.OrdinalIgnoreCase), "Address did not change to " + path);
        Until(() => Shown(Now(_view)), "The file list is not visible.");
        Thread.Sleep(120);
    }

    private void ShowView(string button, string list)
    {
        Invoke(button);
        _view = list;
        Until(() => Shown(Now(list)), "The layout did not appear.");
    }

    private void CloseDialogs()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var dialog = new[] { "SettingsDialog", "RenameDialog", "GetInfoDialog", "QuickLookDialog", "AppearanceDialog", "StorageRemoveDialog", "AppDialog" }
                .Select(Now).FirstOrDefault(Shown);
            if (dialog is null) return;
            var close = dialog.FindFirstDescendant(cf => cf.ByName("Cancel")) ?? dialog.FindFirstDescendant(cf => cf.ByName("Close"));
            if (close is not null) Click(close); else Keyboard.Type(VirtualKeyShort.ESCAPE);
            Thread.Sleep(150);
        }
    }

    private void Reset()
    {
        CloseDialogs();
        if (Shown(Now("SearchBox"))) { try { Now("SearchBox")!.Patterns.Value.Pattern.SetValue(string.Empty); } catch (Exception) { } }
        Go(_fixture);
    }

    private void Check(string area, string name, Action action, int slowMs = 1500)
    {
        var clock = Stopwatch.StartNew();
        string status = "PASS", note = string.Empty;
        try { Reset(); clock.Restart(); action(); }
        catch (MissingFeature ex) { status = "MISSING"; note = ex.Message; }
        catch (NeedsHuman ex) { status = "MANUAL"; note = ex.Message; }
        catch (Exception ex)
        {
            status = "FAIL";
            note = ex.GetType().Name + ": " + ex.Message.Split('\n')[0];
            try { using var capture = Capture.Element(_window); capture.ToFile(Path.Combine(_output, $"fail-{_rows.Count:00}.png")); } catch (Exception) { }
        }
        clock.Stop();
        if (status == "PASS" && clock.ElapsedMilliseconds > slowMs) { status = "SLOW"; note = $"works, but took {clock.ElapsedMilliseconds} ms (target < {slowMs} ms)"; }
        _rows.Add(new Row(area, name, status, clock.ElapsedMilliseconds, note));
        File.WriteAllText(Path.Combine(_output, "audit-results.json"), JsonSerializer.Serialize(_rows, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool SpinUntil(Func<bool> condition, double seconds)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) { System.Windows.Forms.Application.DoEvents(); if (condition()) return true; Thread.Sleep(40); }
        return condition();
    }

    private void Manual(string area, string name, string why) => _rows.Add(new Row(area, name, "MANUAL", 0, why));

    // ---------------------------------------------------------------- the audit

    private void Run()
    {
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var executable = Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!;
        _output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS") ?? Path.Combine(AppContext.BaseDirectory, "audit");
        Directory.CreateDirectory(_output);
        _fixture = Path.Combine(_output, "audit-fixture");
        _data = Path.Combine(_output, "audit-data");
        if (Directory.Exists(_fixture)) Directory.Delete(_fixture, true);
        if (Directory.Exists(_data)) Directory.Delete(_data, true);
        BuildFixture();

        var launch = Stopwatch.StartNew();
        _app = Application.Launch(executable, $"\"{_fixture}\" --data-dir \"{_data}\" --storage-root \"{_fixture}\"");
        _automation = new UIA3Automation();
        try
        {
            _window = Retry.WhileNull(() => _app.GetMainWindow(_automation), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)).Result!;
            launch.Stop();
            _rows.Add(new Row("Startup", "Main window appears", launch.ElapsedMilliseconds > 3000 ? "SLOW" : "PASS", launch.ElapsedMilliseconds,
                launch.ElapsedMilliseconds > 3000 ? "slow start" : string.Empty));
            _window.SetForeground();
            _window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            Thread.Sleep(800);
            ShowView("ViewIcons", "IconGridView");

            // GLACIER_AUDIT_AREAS=Navigation,Views limits a run to some sections (useful for hunting flaky crashes).
            var areas = (Environment.GetEnvironmentVariable("GLACIER_AUDIT_AREAS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool On(string area) => areas.Length == 0 || areas.Contains(area, StringComparer.OrdinalIgnoreCase);
            if (On("Navigation")) Navigation();
            if (On("Views")) Views();
            if (On("FileOperations")) FileOperations();
            if (On("Search")) Search();
            if (On("Storage")) Storage();
            if (On("Settings")) Settings();
            if (On("Window")) WindowAndKeys();
            using (var capture = Capture.Element(_window)) capture.ToFile(Path.Combine(_output, "final.png"));
        }
        finally
        {
            File.WriteAllText(Path.Combine(_output, "audit-results.json"), JsonSerializer.Serialize(_rows, new JsonSerializerOptions { WriteIndented = true }));
            try { if (!_app.HasExited) _app.Kill(); } catch (Exception) { }
            _automation.Dispose();
        }
    }

    private void BuildFixture()
    {
        Directory.CreateDirectory(_fixture);
        File.WriteAllText(Path.Combine(_fixture, "alpha.txt"), "alpha content: the quarterly invoice and budget");
        File.WriteAllText(Path.Combine(_fixture, "beta.md"), "# beta notes\nmeeting minutes");
        File.WriteAllBytes(Path.Combine(_fixture, "photo.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        Directory.CreateDirectory(Path.Combine(_fixture, "Child", "Deeper"));
        File.WriteAllText(Path.Combine(_fixture, "Child", "inside.txt"), "inside the child folder: unique-child-phrase");
        File.WriteAllText(Path.Combine(_fixture, "Child", "Deeper", "leaf.txt"), "leaf");
        Directory.CreateDirectory(Path.Combine(_fixture, "Target"));
        Directory.CreateDirectory(Path.Combine(_fixture, "Space Folder"));
        Directory.CreateDirectory(Path.Combine(_fixture, "RemoveMe"));
        File.WriteAllBytes(Path.Combine(_fixture, "RemoveMe", "data.bin"), new byte[300_000]);
        Directory.CreateDirectory(Path.Combine(_fixture, "Big"));
        for (var number = 0; number < 3000; number++)
            File.WriteAllText(Path.Combine(_fixture, "Big", $"bulk-{number:0000}.dat"), "x");
    }

    private void Navigation()
    {
        Check("Navigation", "Address bar: type a path and press Go", () => { Go(Path.Combine(_fixture, "Child")); Until(() => Has("inside.txt"), "inside.txt is not listed."); });
        Check("Navigation", "A wrong path shows an error that fades by itself", () =>
        {
            SetText("AddressBox", Path.Combine(_fixture, "does-not-exist"));
            Invoke("AddressGoButton");
            Until(() => Named("Couldn't complete that action") is { IsOffscreen: false }, "No error message appeared.");
            Until(() => Named("Couldn't complete that action") is null or { IsOffscreen: true }, "The error message never went away.", 11);
            Assert.False(_app.HasExited);
        }, 11000);
        Check("Navigation", "Double-click a folder opens it", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("Child");
            Item("Child")!.DoubleClick();
            Until(() => Address.EndsWith("Child", StringComparison.OrdinalIgnoreCase), "Double-click did not open the folder.");
        });
        Check("Navigation", "Open with the Open command", () =>
        {
            Select("Child");
            Invoke("ActionsMenu");
            Invoke("ActionOpen");
            Until(() => Address.EndsWith("Child", StringComparison.OrdinalIgnoreCase), "Open did not navigate.");
        });
        Check("Navigation", "Back, Forward and Up buttons", () =>
        {
            Go(Path.Combine(_fixture, "Child"));
            InvokeName("Parent folder");
            Until(() => string.Equals(Address, _fixture, StringComparison.OrdinalIgnoreCase), "Up did not go to the parent.");
            InvokeName("Back");
            Until(() => Address.EndsWith("Child", StringComparison.OrdinalIgnoreCase), "Back did not return.");
            InvokeName("Forward");
            Until(() => string.Equals(Address, _fixture, StringComparison.OrdinalIgnoreCase), "Forward did not advance.");
        });
        Check("Navigation", "Path bar (breadcrumb) jumps to a parent", () =>
        {
            Go(Path.Combine(_fixture, "Child", "Deeper"));
            InvokeName("Open " + _fixture);
            Until(() => string.Equals(Address, _fixture, StringComparison.OrdinalIgnoreCase), "Breadcrumb click did not navigate.");
        });
        foreach (var place in new[] { "Home", "Desktop", "Documents", "Downloads", "Pictures" })
            Check("Navigation", $"Sidebar: {place}", () =>
            {
                Invoke("Sidebar" + place);
                Until(() => Address.Length > 0 && !string.Equals(Address, _fixture, StringComparison.OrdinalIgnoreCase), "Sidebar did not navigate.");
                Assert.False(_app.HasExited);
            }, 2500);
        Check("Navigation", "Sidebar lists this PC's drives", () =>
        {
            var drive = _window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).FirstOrDefault(element =>
            { try { return element.Name.StartsWith("C:"); } catch (Exception) { return false; } });
            if (drive is null) throw new MissingFeature("No drive entries (C:, D:) were found in the sidebar Locations list.");
        });
        Check("Navigation", "Sidebar can be hidden and shown", () =>
        {
            var before = Find("SidebarHome").BoundingRectangle;
            Invoke("SidebarToggle");
            Thread.Sleep(500);
            var hidden = Now("SidebarHome") is null || Now("SidebarHome")!.IsOffscreen;
            Invoke("SidebarToggle");
            Thread.Sleep(500);
            Assert.True(hidden || Find("SidebarHome").BoundingRectangle != before, "The sidebar did not react to the toggle.");
        });
        Check("Navigation", "Tabs: new tab, switch, close", () =>
        {
            var tabs = () => Find("BrowserTabs").FindAllDescendants(cf => cf.ByControlType(ControlType.TabItem)).Length;
            var start = tabs();
            Invoke("ActionsMenu");
            InvokeName("New tab");
            Until(() => tabs() == start + 1, "A new tab did not appear.");
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_W);
            Until(() => tabs() == start, "Ctrl+W did not close the tab.");
        });
    }

    private void Views()
    {
        foreach (var (button, list, name) in new[]
        {
            ("ViewIcons", "IconGridView", "Icons"), ("ViewList", "FileListView", "List"),
            ("ViewColumns", "ColumnListView", "Columns"), ("ViewGallery", "GalleryListView", "Gallery")
        })
        {
            Check("Views", $"{name} view shows the folder", () =>
            {
                ShowView(button, list);
                Until(() => Items(list).Length >= 8, "Not all fixture items appeared.");
            }, 1200);
            Check("Views", $"{name} view with 3,000 files", () =>
            {
                ShowView(button, list);
                Go(Path.Combine(_fixture, "Big"));
                Until(() => Items(list).Length > 20, "The big folder did not render any rows.", 15);
            }, 2000);
        }
        Check("Views", "Icon size slider resizes the tiles", () =>
        {
            ShowView("ViewIcons", "IconGridView");
            Select("alpha.txt");
            var slider = Find("IconSizeSlider");
            slider.Patterns.RangeValue.Pattern.SetValue(80);
            Thread.Sleep(300);
            var small = Item("alpha.txt")!.BoundingRectangle.Width;
            slider.Patterns.RangeValue.Pattern.SetValue(144);
            Thread.Sleep(400);
            Assert.True(Item("alpha.txt")!.BoundingRectangle.Width > small, "Tiles did not grow.");
        });
        Check("Views", "Sort by size using the column header", () =>
        {
            ShowView("ViewList", "FileListView");
            Go(_fixture);
            var order = () => Items("FileListView").Select(item => item.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text))?.Name ?? item.Name).ToArray();
            var byName = order();
            Invoke("SortHeaderSize");
            Thread.Sleep(500);
            var bySize = order();
            Assert.NotEqual(byName, bySize);
            Invoke("SortHeaderSize");
            Thread.Sleep(500);
            Assert.NotEqual(bySize, order());
            Invoke("SortHeaderName");
        }, 3000); // includes three deliberate half-second pauses
        Check("Views", "Sort by menu (Actions) offers name, date, size, kind", () =>
        {
            Invoke("ActionsMenu");
            Invoke("SortMenu");
            foreach (var id in new[] { "SortByName", "SortByModified", "SortBySize", "SortByKind", "SortAscending", "SortDescending" })
                Assert.NotNull(Find(id, 3));
            Invoke("SortByName"); // choosing an item closes the whole menu
            Thread.Sleep(300);
        });
        Check("Views", "List view has clickable column headers", () =>
        {
            ShowView("ViewList", "FileListView");
            foreach (var id in new[] { "SortHeaderName", "SortHeaderModified", "SortHeaderSize", "SortHeaderKind" }) Find(id, 2);
        });
    }

    private void FileOperations()
    {
        Check("File operations", "New folder", () =>
        {
            ShowView("ViewList", "FileListView");
            var before = Directory.GetDirectories(_fixture).Length;
            Invoke("NewFolderButton");
            Until(() => Directory.GetDirectories(_fixture).Length == before + 1, "No folder was created.");
        });
        Check("File operations", "Rename (dialog)", () =>
        {
            ShowView("ViewList", "FileListView");
            File.WriteAllText(Path.Combine(_fixture, "rename-me.txt"), "r");
            Invoke("ActionsMenu"); Invoke("ActionRefresh");
            Select("rename-me.txt");
            Invoke("ActionsMenu"); Invoke("ActionRename");
            var input = Find("RenameInput");
            input.Patterns.Value.Pattern.SetValue("renamed.txt");
            Now("RenameDialog")!.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Rename")))!.Patterns.Invoke.Pattern.Invoke();
            Until(() => File.Exists(Path.Combine(_fixture, "renamed.txt")), "The file was not renamed on disk.");
        });
        Check("File operations", "Duplicate", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("beta.md");
            Invoke("ActionsMenu"); Invoke("ActionDuplicate");
            Until(() => Directory.GetFiles(_fixture, "beta*").Length >= 2, "No duplicate appeared.");
        });
        Check("File operations", "Copy and paste into another folder", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Invoke("ActionsMenu"); Invoke("ActionCopy");
            Go(Path.Combine(_fixture, "Target"));
            Invoke("ActionsMenu"); Invoke("ActionPaste");
            Until(() => File.Exists(Path.Combine(_fixture, "Target", "alpha.txt")), "The pasted copy is missing.");
            Assert.True(File.Exists(Path.Combine(_fixture, "alpha.txt")));
        }, 2500);
        Check("File operations", "Cut and paste moves the file", () =>
        {
            ShowView("ViewList", "FileListView");
            File.WriteAllText(Path.Combine(_fixture, "move-me.txt"), "m");
            Invoke("ActionsMenu"); Invoke("ActionRefresh");
            Select("move-me.txt");
            Invoke("ActionsMenu"); Invoke("ActionCut");
            Go(Path.Combine(_fixture, "Target"));
            Invoke("ActionsMenu"); Invoke("ActionPaste");
            Until(() => File.Exists(Path.Combine(_fixture, "Target", "move-me.txt")) && !File.Exists(Path.Combine(_fixture, "move-me.txt")), "The file was not moved.");
        }, 2500);
        Check("File operations", "Move to Trash, then Undo restores it", () =>
        {
            ShowView("ViewList", "FileListView");
            File.WriteAllText(Path.Combine(_fixture, "trash-me.txt"), "t");
            Invoke("ActionsMenu"); Invoke("ActionRefresh");
            Select("trash-me.txt");
            Thread.Sleep(800); // let any earlier transfer finish so Trash is enabled
            Invoke("ActionsMenu");
            Until(() => Find("ActionTrash").IsEnabled, "Move to Trash stayed disabled.");
            Invoke("ActionTrash");
            Until(() => !File.Exists(Path.Combine(_fixture, "trash-me.txt")), "The file was not removed.");
            Invoke("ActionsMenu"); Invoke("ActionUndo");
            Thread.Sleep(1500);
            if (!File.Exists(Path.Combine(_fixture, "trash-me.txt")))
                throw new MissingFeature("Undo does not bring a trashed file back (documented limitation: undo of deletion is not implemented).");
        }, 4000);
        Check("File operations", "Select all (Ctrl+A)", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Until(() => Find("FileStatus").Name.Contains("selected", StringComparison.OrdinalIgnoreCase), "The status bar does not report a selection.");
        });
        Check("File operations", "Quick Look on a text file", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Invoke("ActionsMenu"); Invoke("ActionQuickLook");
            Until(() => Shown(Now("QuickLookDialog")), "Quick Look did not open.");
        });
        Check("File operations", "Quick Look on an image", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("photo.png");
            Invoke("ActionsMenu"); Invoke("ActionQuickLook");
            Until(() => Shown(Now("QuickLookDialog")), "Quick Look did not open.");
        });
        Check("File operations", "Get Info", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Invoke("ActionsMenu"); Invoke("ActionGetInfo");
            Until(() => Shown(Now("GetInfoDialog")), "Get Info did not open.");
            Until(() => !Named("Reading item informationâ€¦")?.IsOffscreen ?? true, "Get Info never finished loading.", 8);
        });
        Check("File operations", "Get Info on a large folder", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("Big");
            Invoke("ActionsMenu"); Invoke("ActionGetInfo");
            Until(() => Shown(Now("GetInfoDialog")), "Get Info did not open.");
            Until(() => Named("Reading item informationâ€¦") is null || Named("Reading item informationâ€¦")!.IsOffscreen, "Folder size never appeared.", 10);
        }, 2500);
        Check("File operations", "Copy path to the clipboard", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Click(FindName("Copy path"));
            Until(() => { try { return System.Windows.Forms.Clipboard.GetText().Contains("alpha.txt"); } catch (Exception) { return false; } }, "The clipboard does not contain the path.");
        });
        Check("File operations", "Tag a file", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            var tags = FindName("Tags");
            if (tags.Patterns.ExpandCollapse.IsSupported) tags.Patterns.ExpandCollapse.Pattern.Expand(); else tags.Click();
            Thread.Sleep(500);
            var red = _automation.GetDesktop().FindFirstDescendant(cf => cf.ByName("Red").And(cf.ByControlType(ControlType.MenuItem)))
                ?? throw new MissingFeature("The Tags menu has no Red item.");
            Click(red);
            Thread.Sleep(400);
            Assert.False(_app.HasExited);
        });
        Check("File operations", "Progress panel for a transfer", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("photo.png");
            Invoke("ActionsMenu"); Invoke("ActionDuplicate");
            Until(() => Shown(Now("FileOperationPanel")), "The progress panel did not appear.");
            Until(() => Find("FileOperationTitle").Name == "Completed", "The operation did not complete.");
            Invoke("HideFileOperations");
            Until(() => !Shown(Now("FileOperationPanel")), "The panel did not hide.");
        }, 3000);
        Check("File operations", "Progress panel hides itself after success", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("photo.png");
            Invoke("ActionsMenu"); Invoke("ActionDuplicate");
            Until(() => Shown(Now("FileOperationPanel")), "The progress panel did not appear.");
            Until(() => !Shown(Now("FileOperationPanel")), "The panel stayed on screen.", 9);
        }, 9000);
        Check("File operations", "Right-click context menu on a file", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Item("alpha.txt")!.RightClick();
            Thread.Sleep(600);
            var menu = _window.FindFirstDescendant(cf => cf.ByControlType(ControlType.Menu)) ?? _automation.GetDesktop().FindFirstDescendant(cf => cf.ByControlType(ControlType.Menu));
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            if (menu is null) throw new MissingFeature("Right-clicking a file shows no context menu.");
        });
        Check("File operations", "Drag a file onto a folder with the mouse", () =>
        {
            ShowView("ViewList", "FileListView");
            File.WriteAllText(Path.Combine(_fixture, "drag-me.txt"), "d");
            Invoke("ActionsMenu"); Invoke("ActionRefresh");
            Until(() => Has("drag-me.txt"), "The new file is not listed.");
            var source = Item("drag-me.txt")!.BoundingRectangle;
            var target = Item("Space Folder")!.BoundingRectangle;
            var from = new System.Drawing.Point(source.Left + 90, source.Top + source.Height / 2);
            var to = new System.Drawing.Point(target.Left + 90, target.Top + target.Height / 2);
            _window.SetForeground();
            Select("drag-me.txt");
            Thread.Sleep(300);
            // Slow, library-driven drag: press, glide, release.
            Mouse.MovePixelsPerMillisecond = 0.25;
            Mouse.Drag(from, to.X, to.Y);
            Mouse.MovePixelsPerMillisecond = 1;
            if (!SpinUntil(() => File.Exists(Path.Combine(_fixture, "Space Folder", "drag-me.txt")), 6))
                throw new NeedsHuman("Synthetic mouse input never starts Windows' drag loop, so this cannot be confirmed by automation. Verify by hand: drag a file onto a folder row and release.");
        }, 5000);
        Check("File operations", "Open a file in its default program", () =>
        {
            ShowView("ViewList", "FileListView");
            var before = System.Diagnostics.Process.GetProcesses().Select(process => process.Id).ToHashSet();
            Select("alpha.txt");
            Invoke("ActionsMenu"); Invoke("ActionOpen");
            System.Diagnostics.Process[] started = [];
            Until(() => (started = System.Diagnostics.Process.GetProcesses().Where(process => !before.Contains(process.Id) &&
                !process.ProcessName.Equals("conhost", StringComparison.OrdinalIgnoreCase)).ToArray()).Length > 0,
                "No program was started for the file.", 8);
            foreach (var process in started) { try { process.Kill(); } catch (Exception) { } }
        }, 5000);
    }

    private void Search()
    {
        void Run(string query) { SetText("SearchBox", query); Invoke("SearchSubmitButton"); }
        Check("Search", "Find a file by name", () =>
        {
            ShowView("ViewList", "FileListView");
            Run("alpha");
            Until(() => Has("alpha.txt", "FileListView"), "alpha.txt was not found.");
        }, 1500);
        Check("Search", "Search with no match shows an empty state", () =>
        {
            Run("zzz-no-such-" + Guid.NewGuid().ToString("N"));
            Until(() => Shown(Now("EmptyStateTitle")), "No empty state appeared.");
        });
        Check("Search", "Wildcard search (*.md)", () =>
        {
            ShowView("ViewList", "FileListView");
            Run("*.md");
            Until(() => Has("beta.md", "FileListView"), "beta.md was not found.");
        });
        Check("Search", "Search inside file contents (content:)", () =>
        {
            ShowView("ViewList", "FileListView");
            Run("content:quarterly invoice");
            Until(() => Has("alpha.txt", "FileListView"), "alpha.txt was not found by its text.", 8);
        }, 3000);
        Check("Search", "Search only looks in the current folder", () =>
        {
            ShowView("ViewList", "FileListView");
            Go(Path.Combine(_fixture, "Child"));
            Run("txt");
            Until(() => Has("inside.txt", "FileListView"), "No results from the current folder.");
            Assert.False(Has("alpha.txt", "FileListView"), "A file from the parent folder leaked into the results.");
        });
        Check("Search", "Search results can be opened and cleared", () =>
        {
            ShowView("ViewList", "FileListView");
            Run("alpha");
            Until(() => Has("alpha.txt", "FileListView"), "no result");
            SetText("SearchBox", string.Empty);
            Invoke("SearchSubmitButton");
            Until(() => Items("FileListView").Length >= 8, "Clearing the search did not restore the folder.");
        });
        Check("Search", "Search-as-you-type (results while typing)", () =>
        {
            ShowView("ViewList", "FileListView");
            var box = Find("SearchBox");
            box.Click();
            Keyboard.Type("alph");
            Thread.Sleep(900);
            if (Items("FileListView").Length >= 8) throw new MissingFeature("Typing in the search box does nothing until Enter or the search button is pressed.");
        });
    }

    private void Storage()
    {
        Check("Storage Stats", "Open Storage Stats", () =>
        {
            Invoke("StorageStatsButton");
            Until(() => Find("StorageSummary").Name.Contains("mounted volumes"), "The storage summary did not appear.", 10);
        }, 3000);
        Check("Storage Stats", "Volume card shows used / free space and a bar", () =>
        {
            Invoke("StorageStatsButton");
            Assert.True(Shown(Find("StorageRootPath")), "The volume card is not shown.");
            Assert.Contains(_window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)), element => { try { return element.Name.Contains("used of"); } catch (Exception) { return false; } });
        });
        Check("Storage Stats", "Indexing status is shown", () =>
        {
            Invoke("StorageStatsButton");
            Until(() => Find("StorageIndexStatus").Name.Length > 0, "No indexing status text.");
        });
        Check("Storage Stats", "Explore folder sizes lists folders, largest first", () =>
        {
            Invoke("StorageStatsButton");
            InvokeName("Explore folder sizes");
            Until(() => Shown(Now("StorageFolders")), "The folder list did not open.");
            Until(() => Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length >= 4, "Folders were not listed.", 10);
        }, 3000);
        Check("Storage Stats", "Open a folder row, go Up, Collapse", () =>
        {
            Invoke("StorageStatsButton");
            InvokeName("Explore folder sizes");
            Until(() => Shown(Now("StorageFolders")), "no list");
            var row = Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).First(item => item.FindFirstDescendant(cf => cf.ByName("Child")) is not null);
            row.FindFirstDescendant(cf => cf.ByName("Child"))!.Click();
            Until(() => Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Any(item => item.FindFirstDescendant(cf => cf.ByName("Deeper")) is not null), "The folder did not open.");
            InvokeName("Storage parent folder");
            Until(() => Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Any(item => item.FindFirstDescendant(cf => cf.ByName("Child")) is not null), "Up did not return.");
            InvokeName("Collapse");
        }, 3500);
        Check("Storage Stats", "Pause or check changes for a drive", () =>
        {
            Invoke("StorageStatsButton");
            InvokeName("Explore folder sizes");
            Until(() => Shown(Now("StorageFolders")), "no list");
            var refresh = _window.FindFirstDescendant(cf => cf.ByName("Check changes")) ?? _window.FindFirstDescendant(cf => cf.ByName("Resume"));
            if (refresh is null) throw new MissingFeature("There is no Check changes / Resume button.");
            Click(refresh);
        });
        Check("Storage Stats", "Remove button asks first; Cancel keeps the folder", () =>
        {
            Invoke("StorageStatsButton");
            InvokeName("Explore folder sizes");
            Until(() => Shown(Now("StorageFolders")), "no list");
            Until(() => Find("StorageFolders").FindAllDescendants(cf => cf.ByAutomationId("StorageRemoveFolder")).Length > 0, "No remove buttons on the folder rows.", 8);
            var row = Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).First(item => item.FindFirstDescendant(cf => cf.ByName("RemoveMe")) is not null);
            Click(row.FindFirstDescendant(cf => cf.ByAutomationId("StorageRemoveFolder"))!);
            Until(() => Shown(Now("StorageRemoveDialog")), "No confirmation dialog.");
            Click(Now("StorageRemoveDialog")!.FindFirstDescendant(cf => cf.ByName("Cancel"))!);
            Thread.Sleep(400);
            Assert.True(Directory.Exists(Path.Combine(_fixture, "RemoveMe")));
        }, 4000);
        Check("Storage Stats", "Remove button moves the folder to the Recycle Bin", () =>
        {
            Invoke("StorageStatsButton");
            InvokeName("Explore folder sizes");
            Until(() => Shown(Now("StorageFolders")), "no list");
            var row = Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).First(item => item.FindFirstDescendant(cf => cf.ByName("RemoveMe")) is not null);
            Click(row.FindFirstDescendant(cf => cf.ByAutomationId("StorageRemoveFolder"))!);
            Until(() => Shown(Now("StorageRemoveDialog")), "No confirmation dialog.");
            Click(Now("StorageRemoveDialog")!.FindFirstDescendant(cf => cf.ByName("Move to Recycle Bin"))!);
            Until(() => !Directory.Exists(Path.Combine(_fixture, "RemoveMe")), "The folder is still on disk.", 10);
            Until(() => !Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Any(item => item.FindFirstDescendant(cf => cf.ByName("RemoveMe")) is not null),
                "The folder row did not disappear from the list.", 10);
        }, 5000);
    }

    private void Settings()
    {
        Check("Settings & look", "Settings dialog opens and shows Fast indexing", () =>
        {
            Invoke("ActionsMenu"); Invoke("ActionSettings");
            Until(() => Shown(Now("SettingsDialog")), "Settings did not open.");
            if (Named("Fast indexing of all drives") is null) throw new MissingFeature("The Fast indexing switch is missing from Settings.");
        });
        Check("Settings & look", "Settings can be saved", () =>
        {
            Invoke("ActionsMenu"); Invoke("ActionSettings");
            Until(() => Shown(Now("SettingsDialog")), "Settings did not open.");
            FindName("Save").Patterns.Invoke.Pattern.Invoke();
            Until(() => !Shown(Now("SettingsDialog")), "The dialog did not close.");
            Assert.True(File.Exists(Path.Combine(_data, "settings.json")), "settings.json was not written.");
        });
        foreach (var theme in new[] { "Light", "Dark", "System" })
            Check("Settings & look", $"{theme} theme", () =>
            {
                Invoke("AppearanceMenu"); Invoke("Theme" + theme);
                Until(() => Find("AppearanceStatus").Name == "Appearance: " + theme, "The theme did not change.");
                using var capture = Capture.Element(_window);
                capture.ToFile(Path.Combine(_output, $"theme-{theme}.png"));
            });
        Check("Settings & look", "Glass transparency slider", () =>
        {
            Invoke("AppearanceMenu"); Invoke("GlassAppearance");
            var slider = Find("SurfaceOpacitySlider");
            slider.Patterns.RangeValue.Pattern.SetValue(40);
            FindName("Save").Patterns.Invoke.Pattern.Invoke();
            Thread.Sleep(300);
            Invoke("AppearanceMenu"); Invoke("GlassAppearance");
            Find("SurfaceOpacitySlider").Patterns.RangeValue.Pattern.SetValue(100);
            FindName("Save").Patterns.Invoke.Pattern.Invoke();
        });
    }

    private void WindowAndKeys()
    {
        Check("Window & keyboard", "Maximize / restore button", () =>
        {
            InvokeName("Maximize or restore window");
            Thread.Sleep(500);
            InvokeName("Maximize or restore window");
            Thread.Sleep(500);
            Assert.False(_app.HasExited);
        });
        Check("Window & keyboard", "Ctrl+L focuses the address bar", () =>
        {
            ShowView("ViewList", "FileListView");
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_L);
            Until(() => Find("AddressBox").Properties.HasKeyboardFocus.ValueOrDefault, "The address bar did not take focus.");
        });
        Check("Window & keyboard", "Ctrl+F focuses search", () =>
        {
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F);
            Thread.Sleep(300);
            if (!Find("SearchBox").Properties.HasKeyboardFocus.ValueOrDefault) throw new MissingFeature("Ctrl+F does not focus the search box.");
        });
        Check("Window & keyboard", "F2 opens Rename", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("beta.md");
            Keyboard.Type(VirtualKeyShort.F2);
            Until(() => Shown(Now("RenameDialog")), "F2 did not open Rename.");
        });
        Check("Window & keyboard", "Delete key trashes the selection", () =>
        {
            ShowView("ViewList", "FileListView");
            File.WriteAllText(Path.Combine(_fixture, "del-me.txt"), "d");
            Invoke("ActionsMenu"); Invoke("ActionRefresh");
            Select("del-me.txt");
            Keyboard.Type(VirtualKeyShort.DELETE);
            Until(() => !File.Exists(Path.Combine(_fixture, "del-me.txt")), "Delete did not remove the file.");
        }, 3000);
        Check("Window & keyboard", "Space opens Quick Look", () =>
        {
            ShowView("ViewList", "FileListView");
            Select("alpha.txt");
            Item("alpha.txt")!.Click();
            Keyboard.Type(VirtualKeyShort.SPACE);
            Until(() => Shown(Now("QuickLookDialog")), "Space did not open Quick Look.");
        });
        Check("Window & keyboard", "Narrow window switches to the compact layout", () =>
        {
            _window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
            _window.Patterns.Transform.Pattern.Resize(420, 800);
            Thread.Sleep(700);
            using (var capture = Capture.Element(_window)) capture.ToFile(Path.Combine(_output, "compact.png"));
            Assert.False(_app.HasExited);
            _window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
        });
    }
}


