using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using AeroMonitor.Storage;

namespace AeroMonitor.AI;

/// <summary>
/// Manages an isolated, app-owned Ollama instance on 127.0.0.1:11435 without touching
/// any user-installed Ollama service (11434) or global user environment.
/// </summary>
public sealed class IsolatedOllamaManager : IDisposable
{
    public const int IsolatedPort = 11435;
    public static readonly Uri IsolatedUri = new($"http://127.0.0.1:{IsolatedPort}/");

    readonly SemaphoreSlim gate = new(1, 1);
    readonly HttpClient probeHttp = new() { BaseAddress = IsolatedUri, Timeout = TimeSpan.FromSeconds(2) };
    Process? serverProcess;
    bool disposed;

    public bool IsRunning => serverProcess is { HasExited: false };

    public static string? FindBundledExecutable()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "runtime", "ollama", "ollama.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "runtime", "ollama", "ollama.exe"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public bool HasBundledRuntime => FindBundledExecutable() != null;

    public bool HasRegisteredModelsOnDisk()
    {
        try
        {
            string manifests = Path.Combine(AppPaths.OllamaModelsDirectory, "manifests");
            string manifestsV2 = Path.Combine(AppPaths.OllamaModelsDirectory, "manifests-v2");
            return (Directory.Exists(manifests) && Directory.EnumerateFiles(manifests, "*", SearchOption.AllDirectories).Any())
                || (Directory.Exists(manifestsV2) && Directory.EnumerateFiles(manifestsV2, "*", SearchOption.AllDirectories).Any());
        }
        catch (IOException) { return false; }
    }

    static bool IsPortListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == port);
        }
        catch (NetworkInformationException) { return false; }
    }

    static void ApplyIsolatedEnvironment(ProcessStartInfo psi)
    {
        string home = AppPaths.OllamaHomeDirectory;
        string models = AppPaths.OllamaModelsDirectory;
        string temp = AppPaths.OllamaTempDirectory;
        psi.Environment["OLLAMA_HOST"] = $"127.0.0.1:{IsolatedPort}";
        psi.Environment["OLLAMA_NO_CLOUD"] = "1";
        psi.Environment["OLLAMA_MODELS"] = models;
        psi.Environment["HOME"] = home;
        psi.Environment["USERPROFILE"] = home;
        psi.Environment["APPDATA"] = home;
        psi.Environment["LOCALAPPDATA"] = home;
        psi.Environment["TEMP"] = temp;
        psi.Environment["TMP"] = temp;
    }

    public async Task<bool> EnsureStartedAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (disposed) return false;
            if (serverProcess is { HasExited: false }) return true;

            string? exe = FindBundledExecutable();
            if (exe == null) return false;

            if (IsPortListening(IsolatedPort))
                throw new InvalidOperationException($"端口 {IsolatedPort} 已被其他程序占用，为保证隔离安全已跳过启动。");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "serve",
                WorkingDirectory = AppPaths.OllamaRootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            ApplyIsolatedEnvironment(psi);

            var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动内置 Ollama 运行时。");
            // Drain stdout/stderr asynchronously to prevent buffer deadlock
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            serverProcess = proc;

            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                    throw new InvalidOperationException($"内置 Ollama 启动后提前退出（退出码 {proc.ExitCode}）。");
                try
                {
                    using var resp = await probeHttp.GetAsync("api/tags", ct);
                    if (resp.IsSuccessStatusCode) return true;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
                await Task.Delay(400, ct);
            }

            StopCore();
            throw new TimeoutException("内置 Ollama 在预期时间内未就绪。");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RegisterGgufAsync(string ggufPath, string modelName = "qwen-heretic", CancellationToken ct = default)
    {
        if (!File.Exists(ggufPath))
            throw new FileNotFoundException("未找到待注册的 GGUF 模型文件。", ggufPath);

        string exe = FindBundledExecutable()
            ?? throw new FileNotFoundException("未找到内置 Ollama 运行时（runtime/ollama/ollama.exe），无法自动注册模型。");

        await EnsureStartedAsync(ct);

        string modelfile = Path.Combine(AppPaths.OllamaRootDirectory, "Modelfile");
        await File.WriteAllTextAsync(modelfile, $"FROM \"{ggufPath}\"\n", new UTF8Encoding(false), ct);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = AppPaths.OllamaRootDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("create");
        psi.ArgumentList.Add(modelName);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(modelfile);
        ApplyIsolatedEnvironment(psi);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法执行 ollama create。");
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            string err = (await stderrTask).Trim();
            string stdout = (await stdoutTask).Trim();
            string detail = !string.IsNullOrEmpty(err) ? err : stdout;
            throw new InvalidOperationException($"模型注册失败（退出码 {proc.ExitCode}）：{detail}");
        }
        try { File.Delete(modelfile); } catch (IOException) { }
    }

    public static long CleanTempDirectory()
    {
        long freed = 0;
        try
        {
            string tempDir = AppPaths.OllamaTempDirectory;
            if (!Directory.Exists(tempDir)) return 0;
            foreach (string file in Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories))
            {
                try { freed += new FileInfo(file).Length; File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (string dir in Directory.EnumerateDirectories(tempDir))
            {
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return freed;
    }

    public void Stop()
    {
        gate.Wait();
        try { StopCore(); }
        finally { gate.Release(); }
    }

    void StopCore()
    {
        if (serverProcess == null) return;
        try
        {
            if (!serverProcess.HasExited)
            {
                serverProcess.Kill(entireProcessTree: true);
                serverProcess.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            serverProcess.Dispose();
            serverProcess = null;
            CleanTempDirectory();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopCore();
        probeHttp.Dispose();
        gate.Dispose();
    }
}
