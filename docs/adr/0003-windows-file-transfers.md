# ADR 0003: Use Windows storage-item packages for local file transfers

Status: accepted implementation decision, October 28, 2026.

The first functional baseline kept copied file paths inside the view model and did not support drag/drop. This prevented exchanging files with Explorer despite offering Copy and Cut commands.

Use WinRT `DataPackage` storage items for the system clipboard and WinUI drag/drop events in all browsing layouts. `Glacier.Shell.WindowsFileTransfer` resolves storage items and chooses copy/move behavior; the view model continues to invoke `IFileOperations`. File data for outgoing drags is supplied on demand. Completed transfers report their result, and Glacier refreshes after an external move.

This implements the specification's local-file interoperability requirement using Windows' managed transfer APIs. Direct OLE `IDataObject`/`IDropTarget` hosting, virtual file streams, native context menus and `IFileOperation` remain future work. Unsupported virtual items and recursive symbolic links/junctions produce an error. No new elevation, shell registration or background service is required for transfers.

Validation includes temporary-file/junction regression tests and a desktop test for storage-item clipboard export, Explorer-format copy/cut import, a folder drop, and editing shortcuts. Actual application-to-application drag/drop is also listed in the owner checklist.
