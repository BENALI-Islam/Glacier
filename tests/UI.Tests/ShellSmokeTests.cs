using System.Drawing;
using System.Collections.Specialized;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Tools;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Application = FlaUI.Core.Application;

namespace Glacier.UI.Tests;

[Trait("Category", "UI")]
public sealed class ShellSmokeTests
{
    [Fact]
    public void NavigationAndAppearance()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyNavigationAndAppearance(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifyNavigationAndAppearance()
    {
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var executable = Environment.GetEnvironmentVariable("GLACIER_APP_EXE")!;
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")!;
        var fixture = Path.Combine(output, "navigation-" + Guid.NewGuid().ToString("N"));
        var child = Path.Combine(fixture, "Child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "inside.txt"), "Navigation works.");
        using var app = Application.Launch(executable, $"\"{fixture}\" --data-dir \"{fixture}-settings\" --storage-root \"{fixture}\"");
        using var automation = new UIA3Automation();
        Window? window = null;
        try
        {
            window = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(100), throwOnTimeout: true).Result!;
            window.SetForeground();
            AutomationElement Find(string id) => Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId(id)),
                TimeSpan.FromSeconds(4), throwOnTimeout: true).Result!;
            void Invoke(string id) => Find(id).AsButton().Invoke();
            var address = Find("AddressBox").AsTextBox();
            WaitUntil(() => window.FindFirstDescendant(cf => cf.ByName("Child")) is not null, TimeSpan.FromSeconds(5));
            foreach (var view in new[] { "ViewList", "ViewIcons", "ViewColumns", "ViewGallery" })
            {
                Invoke(view);
                var item = Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByName("Child")),
                    TimeSpan.FromSeconds(3), throwOnTimeout: true).Result!;
                window.SetForeground();
                item.DoubleClick();
                WaitUntil(() => address.Text == child, TimeSpan.FromSeconds(3),
                    timeoutMessage: $"Double-click did not open the folder in {view}.");
                window.FindFirstDescendant(cf => cf.ByName("Back"))!.AsButton().Invoke();
                WaitUntil(() => address.Text == fixture, TimeSpan.FromSeconds(3));
            }
            Invoke("ViewList");
            Invoke("StorageStatsButton");
            WaitUntil(() => Find("StorageSummary").Name.Contains("mounted volumes"), TimeSpan.FromSeconds(10));
            window.FindFirstDescendant(cf => cf.ByName("Explore folder sizes"))!.AsButton().Invoke();
            WaitUntil(() => window.FindFirstDescendant(cf => cf.ByName("Folder sizes")) is { IsOffscreen: false },
                TimeSpan.FromSeconds(3), timeoutMessage: "The storage details did not expand.");
            var cancel = window.FindFirstDescendant(cf => cf.ByName("Cancel scan"));
            if (cancel is { IsOffscreen: false }) cancel.AsButton().Invoke();
            using (var capture = Capture.Element(window)) capture.ToFile(Path.Combine(output, "navigation-storage.png"));
            Invoke("SidebarHome");
            WaitUntil(() => address.Text == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) &&
                !Find("FileListView").IsOffscreen, TimeSpan.FromSeconds(5), timeoutMessage: "Home did not leave Storage.");
            Invoke("SidebarDesktop");
            WaitUntil(() => address.Text == Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), TimeSpan.FromSeconds(5));
            window.Patterns.Window.Pattern.SetWindowVisualState(FlaUI.Core.Definitions.WindowVisualState.Maximized);
            Invoke("AppearanceMenu");
            Invoke("GlassAppearance");
            var slider = Find("SurfaceOpacitySlider");
            slider.Patterns.RangeValue.Pattern.SetValue(5);
            window.FindFirstDescendant(cf => cf.ByName("Save"))!.AsButton().Invoke();
            Thread.Sleep(400);
            using (var capture = Capture.Element(window)) capture.ToFile(Path.Combine(output, "maximized-clear.png"));
            Invoke("AppearanceMenu");
            Invoke("GlassAppearance");
            Assert.Equal(5, Find("SurfaceOpacitySlider").Patterns.RangeValue.Pattern.Value.Value);
            Find("SurfaceOpacitySlider").Patterns.RangeValue.Pattern.SetValue(100);
            window.FindFirstDescendant(cf => cf.ByName("Save"))!.AsButton().Invoke();
            Thread.Sleep(400);
            using (var capture = Capture.Element(window)) capture.ToFile(Path.Combine(output, "maximized-tinted.png"));
            Assert.False(app.HasExited);
            window.Close();
        }
        catch
        {
            if (window is not null)
                using (var capture = Capture.Element(window)) capture.ToFile(Path.Combine(output, "navigation-failure.png"));
            throw;
        }
        finally { if (!app.HasExited) app.Kill(); }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout,
        TimeSpan? interval = null, bool throwOnTimeout = true, string? timeoutMessage = null)
    {
        Retry.WhileFalse(() =>
        {
            // This STA owns the test clipboard. Pump OLE messages while the app
            // takes clipboard ownership or requests delayed data from it.
            System.Windows.Forms.Application.DoEvents();
            return condition();
        }, timeout, interval ?? TimeSpan.FromMilliseconds(50), throwOnTimeout,
            timeoutMessage: timeoutMessage);
    }

    private static void SetClipboard(Action write)
    {
        WaitUntil(() =>
        {
            try { write(); return true; }
            catch (ExternalException) { return false; }
        }, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void LaunchesAndSupportsClipboardAndThemes()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyApplication(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifyApplication()
    {
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var executable = Environment.GetEnvironmentVariable("GLACIER_APP_EXE");
        Assert.True(File.Exists(executable), "GLACIER_APP_EXE must point to the built app.");
        foreach (var resource in new[] { "Glacier.App.pri", "App.xbf", "MainWindow.xbf", Path.Combine("Themes", "Tokens.xbf") })
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(executable!)!, resource)),
                $"The application output is missing its WinUI resource: {resource}");
        var output = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")
            ?? Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(output);
        var fixture = Path.Combine(output, "transfers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        Directory.CreateDirectory(Path.Combine(fixture, "Target"));
        File.WriteAllText(Path.Combine(fixture, "sample.txt"), "clipboard contents");
        using var app = Application.Launch(executable!, $"\"{fixture}\" --data-dir \"{Path.Combine(output, "app-data")}\" --storage-root \"{fixture}\"");
        try
        {
            using var automation = new UIA3Automation();
            var window = Retry.WhileNull(() => app.GetMainWindow(automation),
                TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true).Result!;
            Assert.NotNull(window);
            window.SetForeground();
            var windowBounds = window.BoundingRectangle;
            Assert.True(windowBounds.Width > 500 && windowBounds.Height > 400);
            var status = Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("AppearanceStatus")),
                TimeSpan.FromSeconds(10), throwOnTimeout: true).Result!;
            Assert.NotNull(status);
            foreach (var theme in new[] { "Light", "Dark", "System" })
            {
                var appearance = Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("AppearanceMenu")),
                    TimeSpan.FromSeconds(5), throwOnTimeout: true).Result!;
                appearance.AsButton().Invoke();
                var element = Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("Theme" + theme)),
                    TimeSpan.FromSeconds(5), throwOnTimeout: true).Result!;
                Assert.NotNull(element);
                element.Patterns.Invoke.Pattern.Invoke();
                WaitUntil(() => status.Name == "Appearance: " + theme,
                    TimeSpan.FromSeconds(5), throwOnTimeout: true);
                var path = Path.Combine(output, "m0-" + theme.ToLowerInvariant() + ".png");
                // Wait for the compositor; translucent materials vary with the desktop behind them,
                // so validate the broad light/dark appearance rather than an exact opaque color.
                WaitUntil(() =>
                {
                    using var capture = Capture.Element(window);
                    capture.ToFile(path);
                    if (theme == "System") return true;
                    using var bitmap = new Bitmap(path);
                    var pixel = bitmap.GetPixel(bitmap.Width * 3 / 4, bitmap.Height / 4);
                    var luminance = (pixel.R + pixel.G + pixel.B) / 3;
                    return theme == "Light" ? luminance >= 210 : luminance <= 85;
                }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200), throwOnTimeout: true);
            }

            try
            {
                VerifyTransfers(window, fixture);
            }
            catch
            {
                using var failureCapture = Capture.Element(window);
                failureCapture.ToFile(Path.Combine(output, "transfer-failure.png"));
                throw;
            }
            var storageButton = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("StorageStatsButton")),
                TimeSpan.FromSeconds(5), throwOnTimeout: true).Result!;
            storageButton.AsButton().Invoke();
            var storageSummary = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("StorageSummary")),
                TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(250), throwOnTimeout: true).Result!;
            WaitUntil(
                () => storageSummary.Name.Contains("mounted volumes", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(250), throwOnTimeout: true);
            using (var storageCapture = Capture.Rectangle(windowBounds))
                storageCapture.ToFile(Path.Combine(output, "storage-stats.png"));

            Assert.False(app.HasExited);
            window.Close();
            WaitUntil(() => app.HasExited, TimeSpan.FromSeconds(5), throwOnTimeout: true);
        }
        finally
        {
            try
            {
                if (!app.HasExited) app.Kill();
            }
            catch (InvalidOperationException)
            {
                // The launched process may have forwarded to an existing single instance.
            }
        }
    }

    private static void VerifyTransfers(Window window, string fixture)
    {
        // Materialize delayed clipboard data before replacing its original owner.
        var currentClipboard = System.Windows.Forms.Clipboard.GetDataObject();
        var originalClipboard = new DataObject();
        foreach (var format in currentClipboard?.GetFormats(autoConvert: false) ?? [])
        {
            var value = currentClipboard!.GetData(format, autoConvert: false);
            if (value is MemoryStream stream) value = new MemoryStream(stream.ToArray());
            if (value is not null) originalClipboard.SetData(format, autoConvert: false, value);
        }
        Exception? transferFailure = null;
        try
        {
            SetClipboard(() => System.Windows.Forms.Clipboard.SetText("Glacier transfer test"));
            var list = Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByAutomationId("FileListView")),
                TimeSpan.FromSeconds(10), throwOnTimeout: true).Result!.AsListBox();
            var address = window.FindFirstDescendant(cf => cf.ByAutomationId("AddressBox")).AsTextBox();
            Assert.NotNull(address);
            var source = Path.Combine(fixture, "sample.txt");
            var target = Path.Combine(fixture, "Target");

            // Export Glacier's selection using the Windows file-drop clipboard format.
            WaitUntil(() => list.Items.Length == 2, TimeSpan.FromSeconds(10), throwOnTimeout: true);
            var fileBounds = list.Items[1].BoundingRectangle;
            var filePoint = new Point(fileBounds.Left + 60, fileBounds.Top + fileBounds.Height / 2);
            var fileHitTest = SendMessage(window.Properties.NativeWindowHandle.Value, 0x0084, 0,
                (nint)((filePoint.Y << 16) | (filePoint.X & 0xffff)));
            Assert.True(fileHitTest == 1, $"The file area must be HTCLIENT (1), but Windows returned {fileHitTest}.");
            list.Items[1].Select();
            list.Items[1].Focus();
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            WaitUntil(() => System.Windows.Forms.Clipboard.ContainsFileDropList(),
                TimeSpan.FromSeconds(5), throwOnTimeout: true);
            Assert.Contains(source, System.Windows.Forms.Clipboard.GetFileDropList().Cast<string>());

            // A text edit must keep normal editing shortcuts even with a file selected.
            address.Focus();
            address.Text = "text editing stays local";
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            WaitUntil(() => System.Windows.Forms.Clipboard.GetText() == "text editing stays local",
                TimeSpan.FromSeconds(5), throwOnTimeout: true);
            SendKeys(VirtualKeyShort.DELETE);
            Assert.True(File.Exists(source));

            Navigate(target);
            var files = new StringCollection { source };
            SetClipboard(() => System.Windows.Forms.Clipboard.SetFileDropList(files));
            list.Focus();
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            var copied = Path.Combine(target, "sample.txt");
            WaitUntil(() => File.Exists(copied), TimeSpan.FromSeconds(10), throwOnTimeout: true);
            WaitUntil(() => list.Items.Length == 1, TimeSpan.FromSeconds(10), throwOnTimeout: true);
            Assert.Equal("clipboard contents", File.ReadAllText(copied));
            Assert.True(File.Exists(source));

            // Explorer advertises Cut using Preferred DropEffect = DROPEFFECT_MOVE.
            var externalMove = Path.Combine(fixture, "external-move.txt");
            File.WriteAllText(externalMove, "move contents");
            var data = new DataObject();
            data.SetFileDropList(new StringCollection { externalMove });
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(2)));
            SetClipboard(() => System.Windows.Forms.Clipboard.SetDataObject(data, copy: true));
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            WaitUntil(() => File.Exists(Path.Combine(target, "external-move.txt")) && !File.Exists(externalMove),
                TimeSpan.FromSeconds(10), throwOnTimeout: true);

            // Copying without a selection after navigation must not export stale items.
            Navigate(fixture);
            SetClipboard(() => System.Windows.Forms.Clipboard.SetText("selection cleared"));
            list.Focus();
            SendKeys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            Assert.Equal("selection cleared", System.Windows.Forms.Clipboard.GetText());

            // Drag/drop has a separate owner-run gesture check; its delayed Windows
            // data provider and operation rules are covered in Core.Tests.

            void Navigate(string path)
            {
                address.Focus();
                address.Text = path;
                SendKeys(VirtualKeyShort.RETURN);
                WaitUntil(() => address.Text == path, TimeSpan.FromSeconds(5), throwOnTimeout: true);
                var expectedNames = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToArray();
                WaitUntil(() => list.Items.Length == expectedNames.Length && expectedNames.All(name =>
                        list.FindFirstDescendant(cf => cf.ByName(name!)) is not null),
                    TimeSpan.FromSeconds(10), throwOnTimeout: true);
            }

            void EnsureGlacierInput()
            {
                WaitUntil(() => window.Automation.FocusedElement()?.Properties.ProcessId.ValueOrDefault ==
                                       window.Properties.ProcessId.ValueOrDefault,
                    TimeSpan.FromSeconds(3), throwOnTimeout: true,
                    timeoutMessage: "Desktop focus left Glacier. Rerun this test on an idle, unlocked desktop.");
            }

            void SendKeys(params VirtualKeyShort[] keys)
            {
                EnsureGlacierInput();
                if (keys.Length == 1) Keyboard.Type(keys[0]);
                else Keyboard.TypeSimultaneously(keys);
            }
        }
        catch (Exception ex)
        {
            transferFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                SetClipboard(() =>
                {
                    if (originalClipboard.GetFormats().Length == 0) System.Windows.Forms.Clipboard.Clear();
                    else System.Windows.Forms.Clipboard.SetDataObject(originalClipboard, copy: true);
                });
            }
            catch (Exception restoreError) when (transferFailure is not null)
            {
                throw new AggregateException("Transfer verification and clipboard restoration both failed.",
                    transferFailure, restoreError);
            }
        }
    }
}
