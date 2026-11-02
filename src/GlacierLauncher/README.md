# Watchdog launcher

GlacierLauncher.exe is the target registered in folder shell verbs. It forwards requests to the running application over the per-user named pipe, starts the application when needed, and falls back to Explorer when the app is missing or repeatedly exits during startup. The Version 1 implementation is a self-contained .NET single-file executable; replacing it with a smaller native binary remains a later optimization after behavior is validated on the Windows test matrix.
