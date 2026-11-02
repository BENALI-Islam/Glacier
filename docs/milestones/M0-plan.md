# M0: Skeleton

Source: specification sections 3, 4, 6, 8, 9 and 10.

Goal: compile the prescribed solution, launch an unpackaged WinUI 3 shell with Mica and an empty sidebar, switch themes, and exercise the same checks in Windows CI.

Files: solution and shared build configuration; Core interfaces and models; Shell, Indexing, Ipc and Registration libraries; App, Tray and IndexService hosts; reserved native launcher and installer directories; App themes, composition root, logging and window; xUnit and FlaUI projects; Windows workflow and local build scripts.

Tests: dependency boundaries, theme state transitions and notifications, shell launch and light/dark theme switching, screenshot capture. No filesystem, index or registry behavior is claimed by M0.

Risks: initial machine has a runtime but no SDK or Visual Studio; WinUI's XAML compiler needs native prerequisites; interactive desktop automation needs a logged-in Windows session. GitHub CI must be observed separately from a successful local build.

Verification change authorized by the owner: final system integration testing will be performed by the owner, who will provide feedback; a Windows VM is not required for this build session. Registry, services and installer checks remain pending until actually tested.
