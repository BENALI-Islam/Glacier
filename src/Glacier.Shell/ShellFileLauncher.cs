using System.Diagnostics;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Shell;

public sealed class ShellFileLauncher : IFileLauncher
{
    public void Open(FsPath path) =>
        Process.Start(new ProcessStartInfo(path.Value) { UseShellExecute = true });
}
