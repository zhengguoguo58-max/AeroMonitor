using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AeroMonitor.Storage;

namespace AeroMonitor.AI;

// A partial file is never appended unless the server validates the original strong ETag.
public sealed class ResumableDownload
{
    sealed record Metadata(string Url, string ETag, long Length);
    readonly HttpClient http;
    public ResumableDownload() : this(new HttpClientHandler { AllowAutoRedirect = false }) { }
    internal ResumableDownload(HttpMessageHandler handler) { http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; }

    public async Task<string> DownloadAsync(Uri uri, string expectedSha256, IProgress<(long Received, long Total)>? progress, CancellationToken cancellationToken)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("仅允许不含凭据的 HTTPS 下载地址。", nameof(uri));
        if (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("请输入可信来源提供的 64 位 SHA-256。", nameof(expectedSha256));

        string dataDirectory = AppPaths.ModelsDirectory;
        string partial = Path.Combine(dataDirectory, "model-download.partial");
        string metadataPath = Path.Combine(dataDirectory, "model-download.json");
        string completed = Path.Combine(dataDirectory, "model-download.gguf");
        if (File.Exists(completed)) throw new IOException("目标文件已存在，不会覆盖。");

        long offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        Metadata? metadata = File.Exists(metadataPath)
            ? JsonSerializer.Deserialize<Metadata>(await File.ReadAllTextAsync(metadataPath, cancellationToken))
            : null;
        if (offset > 0 && (metadata == null || metadata.Url != uri.AbsoluteUri || offset > metadata.Length))
            throw new InvalidOperationException("断点元数据不匹配；请手动检查临时文件。");
        if (offset == metadata?.Length && offset > 0)
        {
            await CompleteAsync(partial, completed, metadataPath, expectedSha256, cancellationToken);
            return completed;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.TryAddWithoutValidation("If-Range", metadata!.ETag);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        long total;
        if (offset > 0)
        {
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != offset || range.Length != metadata!.Length || response.Headers.ETag?.ToString() != metadata.ETag)
                throw new IOException("服务器未确认断点与原文件一致，已停止以保护已有数据。");
            total = metadata.Length;
        }
        else
        {
            var tag = response.Headers.ETag;
            if (response.StatusCode != HttpStatusCode.OK || tag == null || tag.IsWeak || response.Content.Headers.ContentLength is not long length || length <= 0)
                throw new IOException("服务器未提供可验证的长度和强 ETag，无法安全续传。");
            total = length;
            metadata = new Metadata(uri.AbsoluteUri, tag.ToString(), total);
            await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(metadata), cancellationToken);
        }

        await using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 131072, true))
        await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
        {
            if (output.Length != offset) throw new IOException("临时文件在下载期间发生变化。");
            output.Position = offset;
            byte[] buffer = new byte[131072];
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken)) != 0)
            {
                if (offset + count > total) throw new IOException("服务器返回的数据超过预期长度。");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                offset += count;
                progress?.Report((offset, total));
            }
            if (offset != total) throw new IOException("下载未完成，可稍后继续。");
        }

        await CompleteAsync(partial, completed, metadataPath, expectedSha256, cancellationToken);
        return completed;
    }

    static async Task CompleteAsync(string partial, string completed, string metadataPath, string expectedSha256, CancellationToken cancellationToken)
    {
        await using (var input = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true))
        {
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
            if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 不匹配；未发布文件，请检查可信哈希和临时文件。");
        }
        File.Move(partial, completed);
        File.Delete(metadataPath);
    }
}
