namespace Tests.Fixtures;

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;

public class ServerFixture : IDisposable
{
    private readonly bool _externalServer;
    private readonly bool _dockerContainer;
    private const string TestContainerName = "gv-test-fixture";

    public Process? ServerProcess { get; private set; }
    public bool IsServerRunning => ServerProcess != null || _externalServer || _dockerContainer;
    public IPEndPoint ServerEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 5000);

    public ServerFixture()
    {
        if (Environment.GetEnvironmentVariable("GOODVOICE_EXTERNAL_SERVER") == "1")
        {
            _externalServer = true;
            return;
        }

        // 1. Try local Rust release binary if built
        string serverDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Server"));
        string exeName = OperatingSystem.IsWindows() ? "goodvoice-server.exe" : "goodvoice-server";
        string localBin = Path.Combine(serverDir, "target", "release", exeName);

        if (File.Exists(localBin))
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = localBin,
                Arguments = "--port 5000 --tcp-port 50006 --ws-port 50007 --no-dashboard",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            ServerProcess = Process.Start(startInfo);
            if (ServerProcess != null)
            {
                ServerProcess.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("[Server stdout] " + e.Data); };
                ServerProcess.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("[Server stderr] " + e.Data); };
                ServerProcess.BeginOutputReadLine();
                ServerProcess.BeginErrorReadLine();
                Thread.Sleep(1500);
                return;
            }
        }

        // 2. Fallback: start Rust server via Docker image
        try
        {
            RunDockerCommand($"rm -f {TestContainerName}");
            int exit = RunDockerCommand(
                $"run -d --rm --name {TestContainerName} " +
                "-p 5000:5000/udp -p 50006:50006/tcp -p 50007:50007/tcp " +
                "goodvoice-rust-server --port 5000 --tcp-port 50006 --ws-port 50007 --no-dashboard");
            if (exit == 0)
            {
                _dockerContainer = true;
                Thread.Sleep(1500);
            }
        }
        catch
        {
            // Docker unavailable
        }
    }

    private static int RunDockerCommand(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "docker",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        p?.WaitForExit(10000);
        return p?.ExitCode ?? -1;
    }

    public void Dispose()
    {
        if (_dockerContainer)
        {
            try { RunDockerCommand($"rm -f {TestContainerName}"); } catch { }
        }

        if (ServerProcess != null && !ServerProcess.HasExited)
        {
            try
            {
                ServerProcess.Kill();
                ServerProcess.WaitForExit(3000);
            }
            catch { }
            finally
            {
                ServerProcess.Dispose();
            }
        }
    }
}
