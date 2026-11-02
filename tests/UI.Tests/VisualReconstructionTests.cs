using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Application = FlaUI.Core.Application;

namespace Glacier.UI.Tests;

// These tests deliberately require an interactive desktop and explicit opt-in.
// Run this class alone: ordinary CI should never take over a developer's window.
[CollectionDefinition("Glacier visual desktop", DisableParallelization = true)]
public sealed class VisualDesktopCollection { }

public sealed class VisualDesktopFactAttribute : FactAttribute
{
    public VisualDesktopFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_VISUAL_QA") != "1")
            Skip = "Set GLACIER_VISUAL_QA=1 on an idle interactive desktop to capture the visual matrix.";
    }
}

[Collection("Glacier visual desktop")]
[Trait("Category", "Visual")]
public sealed class VisualReconstructionTests
{
    [VisualDesktopFact]
    public void CapturesResponsiveScreensAndAccessibleActions()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                using var session = new VisualSession();
                session.Run();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class VisualSession : IDisposable
    {
        private static readonly (string Button, string List, string Name)[] Views =
        [
            ("ViewList", "FileListView", "list"),
            ("ViewIcons", "IconGridView", "icons"),
            ("ViewColumns", "ColumnListView", "columns"),
            ("ViewGallery", "GalleryListView", "gallery")
        ];

        private readonly string _executable;
        private readonly string _output;
        private readonly string _fixture;
        private readonly List<VisualResult> _results = [];
        private readonly List<string> _failures = [];
        private readonly List<string> _limitations =
        [
            "Screenshots require visual review; these assertions do not measure contrast or prove pixel fidelity.",
            "Pointer hover, double-click, drag/drop, keyboard focus traversal, and context-menu gestures are not injected by this harness.",
            "Windows high contrast and reduced transparency are not changed by this harness.",
            "Installer screens are a separate executable and are not covered by this application-window test."
        ];
        private Application? _app;
        private UIA3Automation? _automation;
        private Window? _window;
        private nint _handle;
        private string _theme = "unknown";
        private string _viewport = "startup";
        private string _activeList = "FileListView";
        private int _requestedWidth;
        private int _requestedHeight;

        public VisualSession()
        {
            _executable = Environment.GetEnvironmentVariable("GLACIER_APP_EXE") ?? string.Empty;
            Assert.True(File.Exists(_executable), "GLACIER_APP_EXE must point to the app being reviewed.");
            var artifactRoot = Environment.GetEnvironmentVariable("GLACIER_TEST_ARTIFACTS")
                ?? Path.Combine(AppContext.BaseDirectory, "visual-artifacts");
            _output = Path.GetFullPath(Path.Combine(artifactRoot,
                "visual-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]));
            _fixture = Path.Combine(_output, "fixture");
            Directory.CreateDirectory(_output);
        }

        public void Run()
        {
            try
            {
                // Glacier's single-instance pipe is shared across data directories.
                // Never attach to, close, resize, or interact with an existing user instance.
                var existing = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(_executable));
                try
                {
                    Assert.Empty(existing);
                }
                catch
                {
                    throw new InvalidOperationException("A Glacier process is already running. Close it before opting into visual QA; the harness will not touch it.");
                }
                finally { foreach (var process in existing) process.Dispose(); }

                CreateFixture();
                _automation = new UIA3Automation();
                _app = Application.Launch(_executable,
                    $"\"{_fixture}\" --data-dir \"{Path.Combine(_output, "settings")}\" --storage-root \"{_fixture}\"");
                WaitUntil(() =>
                {
                    Assert.False(_app.HasExited, "The launched process exited or forwarded to another Glacier instance.");
                    _window = _app.GetMainWindow(_automation);
                    return _window is not null;
                }, "Glacier did not create its test window.", 30);
                Assert.Equal(_app.ProcessId, _window!.Properties.ProcessId.Value);
                _handle = _window.Properties.NativeWindowHandle.Value;
                _window.SetForeground();
                WaitUntil(() => FindNow("FileListView") is not null, "File list was not created.", 20);

                foreach (var (width, height) in ReadViewports())
                {
                    _requestedWidth = width;
                    _requestedHeight = height;
                    _viewport = $"{width}x{height}";
                    if (!SetViewport(width, height)) continue;
                    foreach (var theme in ReadThemes())
                    {
                        _theme = theme;
                        if (!Step("theme", () => SetTheme(theme), capture: false)) continue;
                        CaptureViewportStates();
                    }
                }

                if (Environment.GetEnvironmentVariable("GLACIER_VISUAL_MAXIMIZED") != "0")
                {
                    _viewport = "maximized";
                    _requestedWidth = _requestedHeight = 0;
                    _window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
                    Settle();
                    foreach (var theme in ReadThemes())
                    {
                        _theme = theme;
                        Step("maximized-list", () =>
                        {
                            SetTheme(theme);
                            Navigate(_fixture);
                            SelectView(Views[0]);
                            CheckShellControls();
                        });
                    }
                }

                Assert.Contains(_results, result => result.Status == "captured");
                Assert.True(_failures.Count == 0,
                    $"Visual QA found {_failures.Count} failed states. See {_output}\\manifest.json\n" + string.Join("\n", _failures));
            }
            catch (Exception ex)
            {
                _failures.Add("Run: " + ex.Message);
                throw;
            }
            finally { WriteManifest(); }
        }

        private void CaptureViewportStates()
        {
            if (!Step("navigation", () =>
                {
                    Navigate(_fixture);
                    SelectView(Views[0]);
                    CheckShellControls();
                })) return;

            if (Environment.GetEnvironmentVariable("GLACIER_STORAGE_APPEARANCE_QA") == "1")
            {
                foreach (var view in Views) SelectView(view);
                CaptureStorageAppearance();
                return;
            }

            if (Environment.GetEnvironmentVariable("GLACIER_NATIVE_DESIGN_QA") == "1")
                CaptureNativeDesignControls();

            if (Environment.GetEnvironmentVariable("GLACIER_VISUAL_LAYOUT_ONLY") == "1")
            {
                foreach (var view in Views)
                    Step("files-" + view.Name, () => SelectView(view));
                if (Environment.GetEnvironmentVariable("GLACIER_EXPLORER_QA") == "1")
                    foreach (var view in Views)
                        Step("long-filename-" + view.Name, () =>
                        {
                            SelectView(view);
                            var name = Directory.GetFiles(_fixture).Select(Path.GetFileName).First(name => name!.StartsWith("A long filename"))!;
                            SelectEntry(name);
                            var list = Find(view.List);
                            var selected = list.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                                .First(item => HasName(item, name));
                            var text = selected.FindFirstDescendant(cf => cf.ByName(name));
                            if (text is not null)
                            {
                                Assert.True(text.BoundingRectangle.Left >= selected.BoundingRectangle.Left - 1);
                                Assert.True(text.BoundingRectangle.Right <= selected.BoundingRectangle.Right + 1,
                                    "The filename extends beyond its item container.");
                            }
                        });
                Step("sidebar-toggled", () =>
                {
                    Invoke("SidebarToggle");
                    CheckControl(Find("SidebarToggle"));
                    CheckControl(Find("AddressBox"));
                }, afterCapture: () => Invoke("SidebarToggle"));
                if (Environment.GetEnvironmentVariable("GLACIER_EXPLORER_QA") == "1") CaptureExplorerTools();
                CaptureStorageOverview();
                return;
            }

            foreach (var view in Views)
            {
                Step("files-" + view.Name, () =>
                {
                    Navigate(_fixture);
                    SelectView(view);
                    Assert.True(Visible(Find(view.List)), "The selected file layout is not visible.");
                });
                Step("selected-" + view.Name, () => SelectEntry("Design notes.txt"));
                Step("open-folder-" + view.Name, () =>
                {
                    SelectEntry("Projects");
                    InvokeAction("ActionOpen");
                    WaitForFolder(Path.Combine(_fixture, "Projects"));
                });
            }

            Step("empty-folder", () =>
            {
                SelectView(Views[0]);
                Navigate(Path.Combine(_fixture, "Empty"));
                Assert.True(Visible(Find("EmptyStateTitle")), "An empty folder needs a visible accessible state.");
            });
            Step("search-empty", () =>
            {
                Navigate(_fixture);
                SetValue("SearchBox", "glacier-visual-no-match-" + Guid.NewGuid().ToString("N"));
                Invoke("SearchSubmitButton");
                WaitUntil(() => Visible(FindNow("EmptyStateTitle")), "Search did not present its empty state.");
            });

            Step("settings", () =>
            {
                Navigate(_fixture);
                InvokeAction("ActionSettings");
                CheckDialog("SettingsDialog");
            }, closeDialog: true);

            foreach (var (entry, state, action, dialog) in new[]
            {
                ("Design notes.txt", "rename", "ActionRename", "RenameDialog"),
                ("Design notes.txt", "get-info", "ActionGetInfo", "GetInfoDialog"),
                ("Design notes.txt", "quick-look-text", "ActionQuickLook", "QuickLookDialog"),
                ("Preview.png", "quick-look-image", "ActionQuickLook", "QuickLookDialog"),
                ("Archive.data", "quick-look-fallback", "ActionQuickLook", "QuickLookDialog"),
                ("Projects", "quick-look-folder", "ActionQuickLook", "QuickLookDialog")
            })
            {
                Step(state, () =>
                {
                    Navigate(_fixture);
                    SelectView(Views[0]);
                    SelectEntry(entry);
                    InvokeAction(action);
                    CheckDialog(dialog);
                }, closeDialog: true);
            }

            Step("appearance", () =>
            {
                Invoke("AppearanceMenu");
                Invoke("GlassAppearance");
                CheckDialog("AppearanceDialog");
                Assert.True(Find("SurfaceOpacitySlider").Patterns.RangeValue.IsSupported);
            }, closeDialog: true);

            foreach (var opacity in new[] { 5d, 100d })
            {
                Step("appearance-" + opacity, () =>
                {
                    Invoke("AppearanceMenu");
                    Invoke("GlassAppearance");
                    var slider = Find("SurfaceOpacitySlider");
                    slider.Patterns.RangeValue.Pattern.SetValue(opacity);
                    Assert.Equal(opacity, slider.Patterns.RangeValue.Pattern.Value.Value);
                    CheckDialog("AppearanceDialog");
                }, closeDialog: true, afterCapture: () =>
                {
                    var save = Find("AppearanceDialog").FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Save")));
                    Assert.NotNull(save);
                    InvokeElement(save!);
                    WaitUntil(() => !Visible(FindNow("AppearanceDialog")), "Appearance changes did not save.");
                    Capture("surface-opacity-" + opacity, "captured", null);
                    Invoke("AppearanceMenu");
                    Invoke("GlassAppearance");
                    Assert.Equal(opacity, Find("SurfaceOpacitySlider").Patterns.RangeValue.Pattern.Value.Value);
                });
            }

            Step("actions-menu", () =>
            {
                Navigate(_fixture);
                SelectEntry("Design notes.txt");
                Invoke("ActionsMenu");
                CheckControl(Find("ActionQuickLook"));
            }, afterCapture: () => Invoke("ActionRefresh"));
            Step("theme-menu", () =>
            {
                Invoke("AppearanceMenu");
                CheckControl(Find("Theme" + _theme));
            }, afterCapture: () => Invoke("Theme" + _theme));

            var sidebarWasHidden = false;
            Step("sidebar", () =>
            {
                sidebarWasHidden = !Visible(FindNow("SidebarHome"));
                if (sidebarWasHidden) Invoke("SidebarToggle");
                CheckControl(Find("SidebarHome"));
            }, afterCapture: () =>
            {
                if (sidebarWasHidden) Invoke("SidebarToggle");
            });

            CaptureStorage();
        }

        private bool CaptureStorageOverview() => Step("storage-overview", () =>
        {
            EnsureSidebarControl("StorageStatsButton");
            Invoke("StorageStatsButton");
            WaitUntil(() => FindNow("StorageSummary")?.Name.Contains("mounted volumes", StringComparison.OrdinalIgnoreCase) == true,
                "Storage overview did not finish loading.", 45);
        });

        private void CaptureStorageAppearance()
        {
            if (!CaptureStorageOverview()) return;
            var summary = Find("StorageSummary").Name;
            var address = Find("AddressBox").Patterns.Value.Pattern.Value.Value;
            foreach (var theme in new[] { "Dark", "Light" })
            {
                _theme = theme;
                if (!Step("storage-theme-collapsed", () =>
                    {
                        SetTheme(theme);
                        Assert.Equal(summary, Find("StorageSummary").Name);
                        Assert.Equal(address, Find("AddressBox").Patterns.Value.Pattern.Value.Value);
                        Assert.True(Visible(Find("StorageStatsHost")), "Theme switching hid storage statistics.");
                    })) return;
            }
            if (!Step("storage-expanded", () =>
                {
                    InvokeElement(FindByName("Explore folder sizes"));
                    WaitUntil(() => Visible(FindNow("StorageFolders")) &&
                        Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length > 0,
                        "Storage folder details did not load.", 30);
                })) return;
            var rows = Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length;
            foreach (var theme in new[] { "Dark", "Light", "System" })
            {
                _theme = theme;
                if (!Step("storage-theme-expanded", () =>
                    {
                        SetTheme(theme);
                        Assert.Equal(summary, Find("StorageSummary").Name);
                        Assert.Equal(address, Find("AddressBox").Patterns.Value.Pattern.Value.Value);
                        Assert.True(Visible(Find("StorageFolders")), "Theme switching collapsed storage details.");
                        Assert.Equal(rows, Find("StorageFolders").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length);
                        CheckControl(FindByName("Collapse"));
                        CheckControl(FindByName("Open folder"));
                    })) return;
            }
            Step("browser-after-storage-themes", () =>
            {
                Navigate(_fixture);
                SelectView(Views[0]);
                WaitForFolder(_fixture);
                CheckShellControls();
            });
        }

        private void CaptureExplorerTools()
        {
            Step("explorer-actions", () =>
            {
                Navigate(_fixture);
                SelectView(Views[0]);
                SelectEntry("Transfer sample");
                Invoke("ActionsMenu");
                CheckControl(Find("ActionDuplicate"));
                CheckControl(Find("ActionCopy"));
            }, afterCapture: () => Invoke("ActionDuplicate"));
            Step("copy-progress", () =>
            {
                WaitUntil(() => Visible(FindNow("FileOperationPanel")), "Copy did not show its progress panel.");
                WaitUntil(() => FindNow("FileOperationTitle")?.Name == "Completed", "Copy did not complete.");
                Assert.True(Directory.Exists(Path.Combine(_fixture, "Transfer sample 2")));
                Assert.Equal(384, Directory.GetFiles(Path.Combine(_fixture, "Transfer sample 2")).Length);
                Assert.Contains("/s", Find("TransferSpeed").Name);
                Assert.True(Visible(Find("TransferSpeedChart")), "The measured transfer-speed curve is missing.");
                CheckControl(Find("HideFileOperations"));
                var panel = Find("FileOperationPanel").BoundingRectangle;
                Assert.True(_window!.BoundingRectangle.Contains(panel), "The progress panel extends outside the window.");
            });
            Step("progress-reopened-after-navigation", () =>
            {
                Invoke("HideFileOperations");
                WaitUntil(() => !Visible(FindNow("FileOperationPanel")), "The panel did not hide.");
                Navigate(Path.Combine(_fixture, "Empty"));
                Invoke("FileOperationsButton");
                WaitUntil(() => Visible(FindNow("FileOperationPanel")), "The toolbar did not reopen progress.");
                Assert.Equal("Completed", Find("FileOperationTitle").Name);
            }, afterCapture: () =>
            {
                Invoke("HideFileOperations");
                Navigate(_fixture);
                InvokeAction("ActionUndo");
                WaitUntil(() => !Directory.Exists(Path.Combine(_fixture, "Transfer sample 2")), "Undo did not remove the duplicate.");
                WaitUntil(() => FindNow("FileOperationTitle")?.Name == "Completed", "Undo did not finish.");
                Invoke("HideFileOperations");
            });
        }

        private void CaptureStorage()
        {
            if (!CaptureStorageOverview()) return;

            Step("storage-expanded", () =>
            {
                var explore = FindByName("Explore folder sizes");
                InvokeElement(explore);
                WaitUntil(() => Visible(FindNow("StorageFolders")) || Visible(FindByNameNow("Cancel scan")),
                    "Storage details did not expand.");
            });
            Step("storage-cancelled", () =>
            {
                var cancel = FindByNameNow("Cancel scan");
                if (Visible(cancel))
                {
                    InvokeElement(cancel!);
                    WaitUntil(() => !Visible(FindByNameNow("Cancel scan")), "Storage scan did not cancel.");
                    _limitations.Add($"{_viewport}/{_theme}: storage expansion and cancellation were exercised; completed folder totals and deeper drill-down were not captured because the live volume scan was cancelled.");
                }
                else
                {
                    _limitations.Add($"{_viewport}/{_theme}: the scan completed before cancellation could be exercised.");
                }
            });
            Step("storage-collapsed", () => InvokeElement(FindByName("Collapse")));
        }

        private bool Step(string state, Action action, bool capture = true,
            bool closeDialog = false, Action? afterCapture = null)
        {
            try
            {
                action();
                Settle();
                if (capture) Capture(state, "captured", null);
                afterCapture?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                var description = $"{_viewport}/{_theme}/{state}: {ex.Message}";
                _failures.Add(description);
                try { Capture(state, "failed", ex.Message); }
                catch (Exception captureError)
                {
                    _results.Add(Result(state, "failed", null, ex.Message + " Screenshot: " + captureError.Message));
                }
                return false;
            }
            finally
            {
                if (closeDialog)
                {
                    try { CloseDialog(); }
                    catch (Exception ex) { _failures.Add($"{_viewport}/{_theme}/{state} close: {ex.Message}"); }
                }
                WriteManifest();
            }
        }

        private void Navigate(string path)
        {
            CloseDialog();
            // Storage hides the browser header, including search. The address
            // control remains available and returns to the active file layout.
            if (Visible(FindNow("SearchBox"))) SetValue("SearchBox", string.Empty);
            SetValue("AddressBox", path);
            Invoke("AddressGoButton");
            WaitForFolder(path);
        }

        private void CaptureNativeDesignControls()
        {
            double smallWidth = 0;
            AutomationElement SelectedNote() => Find("IconGridView")
                .FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                .First(item => HasName(item, "Design notes.txt"));

            Step("icon-size-small", () =>
            {
                Navigate(_fixture);
                SelectView(Views[1]);
                SelectEntry("Design notes.txt");
                var slider = Find("IconSizeSlider");
                CheckControl(slider);
                slider.Patterns.RangeValue.Pattern.SetValue(80);
                Settle();
                smallWidth = SelectedNote().BoundingRectangle.Width;
                Assert.True(SelectedNote().Patterns.SelectionItem.Pattern.IsSelected.Value);
            });
            Step("icon-size-large", () =>
            {
                Find("IconSizeSlider").Patterns.RangeValue.Pattern.SetValue(144);
                WaitUntil(() =>
                {
                    var note = SelectedNote();
                    if (note.Patterns.ScrollItem.IsSupported) note.Patterns.ScrollItem.Pattern.ScrollIntoView();
                    return note.BoundingRectangle.Width > smallWidth;
                },
                    "Increasing icon size did not resize the file tile.");
                Assert.True(SelectedNote().Patterns.SelectionItem.Pattern.IsSelected.Value);
            }, afterCapture: () => Find("IconSizeSlider").Patterns.RangeValue.Pattern.SetValue(112));
            Step("breadcrumb-navigation", () =>
            {
                SelectView(Views[0]);
                SelectEntry("Projects");
                InvokeAction("ActionOpen");
                WaitForFolder(Path.Combine(_fixture, "Projects"));
                InvokeElement(FindByName("Open " + _fixture));
                WaitForFolder(_fixture);
            });
            Step("search-match", () =>
            {
                Navigate(_fixture);
                SelectView(Views[0]);
                SetValue("SearchBox", "Design notes");
                Invoke("SearchSubmitButton");
                WaitUntil(() => Find("FileListView").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)) is { Length: 1 } entries
                    && HasName(entries[0], "Design notes.txt"), "Search did not return the matching file.");
            }, afterCapture: () =>
            {
                SetValue("SearchBox", string.Empty);
                Invoke("SearchSubmitButton");
                WaitForFolder(_fixture);
            });
            Step("columns-empty-preview", () =>
            {
                Navigate(_fixture);
                SelectView(Views[2]);
                CheckControl(Find("ColumnEmptyHint"));
                Assert.False(Visible(FindNow("ColumnQuickLookButton")), "Quick Look is shown without a selected file.");
            });
            var longName = Directory.GetFiles(_fixture).Select(Path.GetFileName)
                .First(name => name!.StartsWith("A long filename"))!;
            Step("columns-selected-preview", () =>
            {
                SelectEntry(longName);
                WaitUntil(() => Visible(FindNow("ColumnQuickLookButton")), "Selecting a file did not reveal Quick Look.");
                CheckControl(Find("ColumnQuickLookButton"));
                CheckControl(Find("ColumnPreviewName"));
                Assert.Equal(longName, Find("ColumnPreviewName").Name);
            });
            Step("columns-preview-quick-look", () =>
            {
                Invoke("ColumnQuickLookButton");
                CheckDialog("QuickLookDialog");
            }, closeDialog: true);
            Step("gallery-empty-preview", () =>
            {
                Navigate(_fixture);
                SelectView(Views[3]);
                CheckControl(Find("GalleryHint"));
                Assert.Equal("Select a file to preview", Find("GalleryHint").Name);
                Assert.False(Visible(FindNow("GalleryQuickLookButton")), "Gallery Quick Look is shown without a selected file.");
            });
            Step("gallery-selected-preview", () =>
            {
                SelectEntry(longName);
                WaitUntil(() => Visible(FindNow("GalleryQuickLookButton")), "Gallery did not reveal the selected-file action.");
                CheckControl(Find("GalleryQuickLookButton"));
                CheckControl(Find("GalleryHint"));
            });
            Navigate(_fixture);
            SelectView(Views[0]);
        }

        private void WaitForFolder(string path)
        {
            var expected = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToArray();
            WaitUntil(() =>
            {
                if (!string.Equals(FindNow("AddressBox")?.Patterns.Value.Pattern.Value.Value,
                        path, StringComparison.OrdinalIgnoreCase)) return false;
                var list = FindNow(_activeList);
                if (!Visible(list)) return false;
                var entries = list!.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem));
                return entries.Length == expected.Length && expected.All(name =>
                    entries.Any(entry => HasName(entry, name!)));
            }, "Navigation did not show the expected fixture contents: " + path, 15);
        }

        private void SelectView((string Button, string List, string Name) view)
        {
            Invoke(view.Button);
            _activeList = view.List;
            WaitUntil(() => Visible(FindNow(view.List)), "File layout did not become visible: " + view.Name);
        }

        private void SelectEntry(string name)
        {
            AutomationElement? item = null;
            WaitUntil(() =>
            {
                item = Find(_activeList).FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                    .FirstOrDefault(candidate => HasName(candidate, name));
                return item is not null;
            }, "Fixture entry not found: " + name);
            Assert.True(item!.Patterns.SelectionItem.IsSupported, "File entries must support accessible selection.");
            item.Patterns.SelectionItem.Pattern.Select();
            if (item.Patterns.ScrollItem.IsSupported) item.Patterns.ScrollItem.Pattern.ScrollIntoView();
            Assert.True(item.Patterns.SelectionItem.Pattern.IsSelected.Value);
        }

        private static bool HasName(AutomationElement element, string name) =>
            element.Name == name || element.FindFirstDescendant(cf => cf.ByName(name)) is not null;

        private void SetTheme(string theme)
        {
            Invoke("AppearanceMenu");
            Invoke("Theme" + theme);
            WaitUntil(() => FindNow("AppearanceStatus")?.Name == "Appearance: " + theme,
                "Theme status did not update to " + theme);
        }

        private void InvokeAction(string id)
        {
            Invoke("ActionsMenu");
            Invoke(id);
        }

        private void Invoke(string id) => InvokeElement(Find(id));

        private static void InvokeElement(AutomationElement element)
        {
            Assert.True(element.IsEnabled, "Control is disabled: " + element.Name);
            if (element.Patterns.Invoke.IsSupported) element.Patterns.Invoke.Pattern.Invoke();
            else if (element.Patterns.ExpandCollapse.IsSupported) element.Patterns.ExpandCollapse.Pattern.Expand();
            else throw new InvalidOperationException("Control has no accessible Invoke/Expand pattern: " + element.Name);
        }

        private void SetValue(string id, string value)
        {
            var element = Find(id);
            Assert.True(element.Patterns.Value.IsSupported, id + " requires the UIA Value pattern.");
            element.Patterns.Value.Pattern.SetValue(value);
        }

        private AutomationElement Find(string id)
        {
            AutomationElement? element = null;
            WaitUntil(() => (element = FindNow(id)) is not null, "Automation ID not found: " + id);
            return element!;
        }

        private AutomationElement? FindNow(string id)
        {
            var element = _window!.FindFirstDescendant(cf => cf.ByAutomationId(id));
            if (element is not null) return element;
            // Native flyouts have their own top-level provider. Restrict the
            // traversal to this owned process before searching its children.
            foreach (var window in _automation!.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_app!.ProcessId)))
            {
                element = window.FindFirstDescendant(cf => cf.ByAutomationId(id));
                if (element is not null) return element;
            }
            return null;
        }

        private AutomationElement FindByName(string name)
        {
            AutomationElement? element = null;
            WaitUntil(() => Visible(element = FindByNameNow(name)), "Visible control not found: " + name);
            return element!;
        }

        private AutomationElement? FindByNameNow(string name)
        {
            var element = _window!.FindAllDescendants(cf => cf.ByName(name)).FirstOrDefault(Visible);
            if (element is not null) return element;
            foreach (var window in _automation!.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_app!.ProcessId)))
            {
                element = window.FindAllDescendants(cf => cf.ByName(name)).FirstOrDefault(Visible);
                if (element is not null) return element;
            }
            return null;
        }

        private void EnsureSidebarControl(string id)
        {
            if (!Visible(FindNow(id))) Invoke("SidebarToggle");
            WaitUntil(() => Visible(FindNow(id)), "Sidebar control did not become visible: " + id);
        }

        private void CheckShellControls()
        {
            foreach (var id in new[] { "AddressBox", "AddressGoButton", "SearchBox", "SearchSubmitButton", "ActionsMenu", "AppearanceMenu" })
                CheckControl(Find(id));
            foreach (var view in Views) CheckControl(Find(view.Button));
        }

        private void CheckControl(AutomationElement element)
        {
            var id = element.Properties.AutomationId.ValueOrDefault ?? element.Properties.Name.ValueOrDefault ?? "unnamed";
            Assert.True(Visible(element), "Control is not visible: " + id);
            Assert.False(string.IsNullOrWhiteSpace(element.Properties.Name.ValueOrDefault), "Control needs an accessible name: " + id);
            var bounds = element.BoundingRectangle;
            var windowBounds = _window!.BoundingRectangle;
            windowBounds.Inflate(2, 2);
            Assert.True(windowBounds.Contains(bounds), "Control is outside the window: " + id);
            Assert.True(bounds.Width >= 16 && bounds.Height >= 16, "Control has an unusable hit area: " + id);
        }

        private void CheckDialog(string id)
        {
            // A ContentDialog enters the automation tree before its opening
            // animation has supplied visible bounds. Wait for the same visible
            // state we assert instead of accepting the first created provider.
            AutomationElement? dialog = null;
            WaitUntil(() => Visible(dialog = FindNow(id)), "Dialog did not become visible: " + id);
            CheckControl(dialog!);
            var close = DialogCloseButton(dialog!);
            Assert.NotNull(close);
            CheckControl(close!);
            Assert.True(close!.Patterns.Invoke.IsSupported, "Dialog needs an accessible dismiss action.");
        }

        private void CloseDialog()
        {
            foreach (var id in new[] { "SettingsDialog", "AppearanceDialog", "RenameDialog", "GetInfoDialog", "QuickLookDialog", "ErrorDialog", "AppDialog" })
            {
                var dialog = FindNow(id);
                if (!Visible(dialog)) continue;
                var close = DialogCloseButton(dialog!);
                if (close is null) throw new InvalidOperationException("No safe dismiss action for " + id);
                // Never Save Settings or invoke Open on an external file.
                InvokeElement(close);
                WaitUntil(() => !Visible(FindNow(id)), "Dialog did not close: " + id);
            }
        }

        private static AutomationElement? DialogCloseButton(AutomationElement dialog) =>
            dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Button)).FirstOrDefault(button =>
                button.Properties.Name.ValueOrDefault is "Cancel" or "Close" || button.Properties.AutomationId.ValueOrDefault == "CloseButton");

        private bool SetViewport(int width, int height)
        {
            _window!.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
            var screen = System.Windows.Forms.Screen.AllScreens.OrderByDescending(item => item.WorkingArea.Width * item.WorkingArea.Height).First();
            SetWindowPos(_handle, 0, screen.WorkingArea.Left, screen.WorkingArea.Top, 0, 0, 0x0001 | 0x0004 | 0x0010);
            Settle();
            var scale = GetDpiForWindow(_handle) / 96d;
            GetWindowRect(_handle, out var outer);
            GetClientRect(_handle, out var client);
            var physicalWidth = (int)Math.Round(width * scale) + outer.Width - client.Width;
            var physicalHeight = (int)Math.Round(height * scale) + outer.Height - client.Height;
            if (physicalWidth > screen.WorkingArea.Width || physicalHeight > screen.WorkingArea.Height)
            {
                var message = $"Requested {width}x{height} logical client pixels needs {physicalWidth}x{physicalHeight} physical pixels at {scale * 100:0}% DPI; monitor work area is {screen.WorkingArea.Width}x{screen.WorkingArea.Height}. No clipped screenshot was accepted.";
                _limitations.Add(message);
                _results.Add(Result("viewport", "unavailable", null, message));
                if (Environment.GetEnvironmentVariable("GLACIER_VISUAL_REQUIRE_ALL_VIEWPORTS") == "1") _failures.Add(message);
                WriteManifest();
                return false;
            }
            Assert.True(SetWindowPos(_handle, 0, screen.WorkingArea.Left, screen.WorkingArea.Top,
                physicalWidth, physicalHeight, 0x0004 | 0x0010), "Could not resize the test window.");
            Settle();
            GetClientRect(_handle, out client);
            var actualWidth = client.Width / scale;
            var actualHeight = client.Height / scale;
            if (Math.Abs(actualWidth - width) > 2 || Math.Abs(actualHeight - height) > 2)
            {
                var message = $"Window constraints prevented {_viewport}: actual client size is {actualWidth:0.#}x{actualHeight:0.#} logical pixels.";
                _failures.Add(message);
                Capture("viewport", "failed", message);
                return false;
            }
            return true;
        }

        private void Capture(string state, string status, string? message)
        {
            Assert.Equal(_app!.ProcessId, _window!.Properties.ProcessId.Value);
            if (_requestedWidth > 0 && status != "failed")
            {
                GetClientRect(_handle, out var current);
                var scale = GetDpiForWindow(_handle) / 96d;
                Assert.True(Math.Abs(current.Width / scale - _requestedWidth) <= 2 &&
                    Math.Abs(current.Height / scale - _requestedHeight) <= 2,
                    "The test window was resized during the run; this screenshot would not represent the requested viewport.");
            }
            Assert.True(SetForegroundWindow(_handle) || GetForegroundWindow() == _handle,
                "Windows did not foreground the test window; screenshot validity cannot be guaranteed.");
            Settle();
            Assert.Equal(_handle, GetForegroundWindow());
            var folder = Path.Combine(_output, _viewport, _theme.ToLowerInvariant());
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, state + (status == "failed" ? "-failed" : string.Empty) + ".png");
            using (var capture = FlaUI.Core.Capturing.Capture.Element(_window)) capture.ToFile(path);
            _results.Add(Result(state, status, Path.GetRelativePath(_output, path), message));
        }

        private VisualResult Result(string state, string status, string? screenshot, string? message)
        {
            var dpi = _handle == 0 ? 96u : GetDpiForWindow(_handle);
            var scale = dpi == 0 ? 1 : dpi / 96d;
            NativeRect client = default;
            if (_handle != 0) GetClientRect(_handle, out client);
            return new VisualResult(_viewport, _theme, state, status, screenshot, message,
                _requestedWidth, _requestedHeight, client.Width, client.Height,
                Math.Round(client.Width / scale, 2), Math.Round(client.Height / scale, 2), (int)(scale * 96));
        }

        private void WriteManifest() => File.WriteAllText(Path.Combine(_output, "manifest.json"),
            JsonSerializer.Serialize(new
            {
                CapturedAtUtc = DateTime.UtcNow,
                Executable = Path.GetFullPath(_executable),
                ExecutableModifiedAtUtc = File.GetLastWriteTimeUtc(_executable),
                Fixture = _fixture,
                InputMethod = "UI Automation Invoke, Value, SelectionItem, RangeValue; native resize of the owned window; no keyboard, mouse or clipboard injection",
                Results = _results,
                Failures = _failures,
                Limitations = _limitations.Distinct().ToArray()
            }, new JsonSerializerOptions { WriteIndented = true }));

        private void CreateFixture()
        {
            Directory.CreateDirectory(Path.Combine(_fixture, "Projects"));
            Directory.CreateDirectory(Path.Combine(_fixture, "Empty"));
            File.WriteAllText(Path.Combine(_fixture, "Projects", "Architecture.txt"), "A real child directory for navigation verification.\n");
            File.WriteAllText(Path.Combine(_fixture, "Design notes.txt"),
                "Glacier visual review\n\nA predictable text preview fixture.\nLine wrapping and scrolling must preserve the document.\n" + new string('x', 240));
            File.WriteAllBytes(Path.Combine(_fixture, "Archive.data"), new byte[4096]);
            File.WriteAllText(Path.Combine(_fixture, "A long filename that should truncate without hiding adjacent metadata.txt"), "Long-name layout fixture.");
            if (Environment.GetEnvironmentVariable("GLACIER_EXPLORER_QA") == "1")
            {
                var transfer = Directory.CreateDirectory(Path.Combine(_fixture, "Transfer sample")).FullName;
                var bytes = new byte[64 * 1024];
                for (var index = 0; index < 384; index++) File.WriteAllBytes(Path.Combine(transfer, $"file-{index:000}.bin"), bytes);
            }
            for (var index = 1; index <= 7; index++)
                File.WriteAllText(Path.Combine(_fixture, $"Document {index:00}.md"), new string('a', index * 1024));
            using var bitmap = new Bitmap(720, 480);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.FromArgb(224, 237, 244));
            using var blue = new SolidBrush(Color.FromArgb(75, 138, 180));
            using var pale = new SolidBrush(Color.FromArgb(245, 249, 251));
            graphics.FillRectangle(blue, 0, 260, 720, 220);
            graphics.FillEllipse(pale, 290, 80, 140, 140);
            bitmap.Save(Path.Combine(_fixture, "Preview.png"), ImageFormat.Png);
        }

        private static IEnumerable<(int Width, int Height)> ReadViewports()
        {
            var value = Environment.GetEnvironmentVariable("GLACIER_VISUAL_VIEWPORTS")
                ?? "1440x900,1280x800,768x1024,390x844";
            foreach (var viewport in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dimensions = viewport.Split('x');
                if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out var width) || !int.TryParse(dimensions[1], out var height) || width < 200 || height < 300)
                    throw new ArgumentException("GLACIER_VISUAL_VIEWPORTS must contain logical sizes such as 1440x900,390x844.");
                yield return (width, height);
            }
        }

        private static string[] ReadThemes()
        {
            var themes = (Environment.GetEnvironmentVariable("GLACIER_VISUAL_THEMES") ?? "Light,Dark")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.All(themes, theme => Assert.Contains(theme, new[] { "Light", "Dark", "System" }));
            return themes;
        }

        private static bool Visible(AutomationElement? element) =>
            element is not null && !element.IsOffscreen && element.BoundingRectangle.Width > 0 && element.BoundingRectangle.Height > 0;

        private static void WaitUntil(Func<bool> condition, string message, int seconds = 8)
        {
            var timer = Stopwatch.StartNew();
            Exception? lastTimeout = null;
            while (timer.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                System.Windows.Forms.Application.DoEvents();
                // UIA may time out while a native popup or live region changes.
                // Retry only that transient error, within the original deadline.
                try { if (condition()) return; }
                catch (Exception ex) when (ex.HResult == unchecked((int)0x80131505)) { lastTimeout = ex; }
                Thread.Sleep(60);
            }
            throw new TimeoutException(message, lastTimeout);
        }

        private void Settle()
        {
            // Wait for stable native bounds across several compositor frames. This
            // avoids saving the first transitional size after a responsive reflow.
            var last = Rectangle.Empty;
            var stable = 0;
            WaitUntil(() =>
            {
                var next = _window!.BoundingRectangle;
                stable = next == last ? stable + 1 : 0;
                last = next;
                return stable >= 4;
            }, "Window layout did not settle.");
        }

        public void Dispose()
        {
            if (_app is not null)
            {
                try
                {
                    if (!_app.HasExited && _window?.Properties.ProcessId.ValueOrDefault == _app.ProcessId)
                    {
                        _window.Patterns.Window.Pattern.Close();
                        var closing = Stopwatch.StartNew();
                        while (!_app.HasExited && closing.Elapsed < TimeSpan.FromSeconds(3))
                        {
                            System.Windows.Forms.Application.DoEvents();
                            Thread.Sleep(60);
                        }
                    }
                    if (!_app.HasExited) _app.Kill();
                }
                finally { _app.Dispose(); }
            }
            _automation?.Dispose();
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(nint window, out NativeRect rectangle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(nint window, out NativeRect rectangle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(nint window);
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
            public readonly int Width => Right - Left;
            public readonly int Height => Bottom - Top;
        }

        private sealed record VisualResult(string Viewport, string Theme, string State, string Status,
            string? Screenshot, string? Message, int RequestedLogicalWidth, int RequestedLogicalHeight,
            int ClientPhysicalWidth, int ClientPhysicalHeight, double ClientLogicalWidth, double ClientLogicalHeight, int Dpi);
    }
}
