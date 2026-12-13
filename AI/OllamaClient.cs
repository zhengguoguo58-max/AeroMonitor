using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AeroMonitor.AI;

public record RunningModelInfo(string Name, long SizeBytes, long SizeVramBytes);

public sealed class OllamaClient
{
    public static readonly Uri SystemUri = new("http://127.0.0.1:11434/");
    const string DefaultModel = "qwen-heretic";

    Uri activeEndpoint = SystemUri;
    public Uri ActiveEndpoint => activeEndpoint;
    public bool UsingIsolatedRuntime => activeEndpoint.Port == IsolatedOllamaManager.IsolatedPort;
    public bool IsGenerating { get; private set; }
    public long? LastFirstTokenMs { get; private set; }
    public long? LastLatencyMs { get; private set; }

    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public async Task<bool> HasModelAsync(Uri? endpoint = null, CancellationToken ct = default)
    {
        Uri target = endpoint ?? activeEndpoint;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await http.GetAsync(new Uri(target, "api/tags"), timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        if (!json.RootElement.TryGetProperty("models", out var models)) return false;
        bool found = models.EnumerateArray().Any(x =>
            x.TryGetProperty("name", out var n) &&
            (n.GetString() == DefaultModel || n.GetString() == DefaultModel + ":latest"));
        if (found) activeEndpoint = target;
        return found;
    }

    public async Task<List<RunningModelInfo>> GetRunningModelsAsync(CancellationToken ct = default)
    {
        var result = new List<RunningModelInfo>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await http.GetAsync(new Uri(activeEndpoint, "api/ps"), timeout.Token);
            if (!response.IsSuccessStatusCode) return result;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (!json.RootElement.TryGetProperty("models", out var models)) return result;
            foreach (var m in models.EnumerateArray())
            {
                string name = m.TryGetProperty("name", out var n) ? (n.GetString() ?? "unknown") : "unknown";
                long size = m.TryGetProperty("size", out var s) && s.TryGetInt64(out long sv) ? sv : 0;
                long vram = m.TryGetProperty("size_vram", out var v) && v.TryGetInt64(out long vv) ? vv : 0;
                result.Add(new RunningModelInfo(name, size, vram));
            }
        }
        catch (Exception) { }
        return result;
    }

    public void UseEndpoint(Uri endpoint) => activeEndpoint = endpoint;

    /// <summary>
    /// Pre-loads the model into VRAM/RAM so the first user question answers with near-zero cold start.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var body = new { model = DefaultModel, prompt = "", keep_alive = "5m" };
            using var resp = await http.PostAsJsonAsync(new Uri(activeEndpoint, "api/generate"), body, timeout.Token);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Releases model from VRAM cleanly when AI is turned off or app exits.
    /// </summary>
    public void UnloadModelFireAndForget()
    {
        try
        {
            var body = new { model = DefaultModel, prompt = "", keep_alive = 0 };
            _ = http.PostAsJsonAsync(new Uri(activeEndpoint, "api/generate"), body);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// High-speed streaming generation:
    /// - stream=true for instant first token
    /// - keep_alive="5m" to avoid 3-8s cold reload between questions
    /// - think=false, num_ctx=2048, num_predict=512, temperature=0.2 for minimal latency
    /// </summary>
    public async Task<string> AskStreamAsync(
        string compactSnapshot,
        string question,
        Action<string> onPartialText,
        CancellationToken ct = default)
    {
        var body = new
        {
            model = DefaultModel,
            stream = true,
            think = false,
            keep_alive = "5m",
            options = new
            {
                num_ctx = 2048,
                num_predict = 512,
                temperature = 0.2,
                top_p = 0.85
            },
            prompt =
                "你是电脑只读诊断助手。只依据下方数据简明中文回答，严禁编造未出现的数值或故障。" +
                "按「事实」「推测」「建议」三段输出，每段 1-3 句，直奔重点。\n" +
                "数据：" + compactSnapshot + "\n问题：" + question
        };

        var sw = Stopwatch.StartNew();
        IsGenerating = true;
        LastFirstTokenMs = null;
        var sb = new StringBuilder(512);
        long lastUiPushMs = 0;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(activeEndpoint, "api/generate"))
            {
                Content = JsonContent.Create(body)
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!reader.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();
                string? line = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("response", out var chunkEl))
                {
                    string? chunk = chunkEl.GetString();
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        if (LastFirstTokenMs == null)
                            LastFirstTokenMs = sw.ElapsedMilliseconds;
                        sb.Append(chunk);

                        // Throttle UI updates slightly (~30fps) to keep WPF silky smooth while streaming
                        long nowMs = sw.ElapsedMilliseconds;
                        if (nowMs - lastUiPushMs >= 33)
                        {
                            lastUiPushMs = nowMs;
                            onPartialText(sb.ToString());
                        }
                    }
                }
                if (doc.RootElement.TryGetProperty("done", out var doneEl) && doneEl.GetBoolean())
                    break;
            }

            string final = sb.ToString().Trim();
            if (string.IsNullOrEmpty(final)) final = "空响应";
            if (!(final.Contains("事实") && final.Contains("建议")))
                final += "\n\n[核验提示] 请对照首页实时数据自行判断，勿直接作为故障结论。";

            onPartialText(final);
            return final;
        }
        finally
        {
            sw.Stop();
            LastLatencyMs = sw.ElapsedMilliseconds;
            IsGenerating = false;
        }
    }
}
