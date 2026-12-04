using System.Diagnostics;
using System.Net;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Downloads upstream raw dataset files atomically with retry support.
/// </summary>
public interface IBenchmarkDatasetFileDownloader
{
    Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// HTTP implementation of <see cref="IBenchmarkDatasetFileDownloader"/> using <see cref="HttpClient"/>.
/// </summary>
public sealed class HttpBenchmarkDatasetFileDownloader : IBenchmarkDatasetFileDownloader
{
    private const int MaxAttempts = 4;
    private const int CopyBufferSize = 81920;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(2);
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _retryDelay;

    public HttpBenchmarkDatasetFileDownloader(HttpClient httpClient)
        : this(httpClient, DefaultRetryDelay)
    {
    }

    internal HttpBenchmarkDatasetFileDownloader(HttpClient httpClient, TimeSpan retryDelay)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _retryDelay = retryDelay;
    }

    public async Task DownloadFileAsync(
        string url,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new BenchmarkDatasetException("Download URL cannot be empty.", destinationPath);
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new BenchmarkDatasetException("Destination path cannot be empty.", destinationPath);
        }

        var fullDestPath = Path.GetFullPath(destinationPath.Trim());
        var directory = Path.GetDirectoryName(fullDestPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullDestPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryDeleteTempFile(tempPath);

                try
                {
                    using var response = await _httpClient
                        .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using (var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var destStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: CopyBufferSize, useAsync: true))
                    {
                        await sourceStream.CopyToAsync(destStream, cancellationToken).ConfigureAwait(false);
                        await destStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    var info = new FileInfo(tempPath);
                    if (!info.Exists || info.Length == 0)
                    {
                        throw new BenchmarkDatasetException($"Downloaded file from '{url}' is empty.", fullDestPath);
                    }

                    File.Move(tempPath, fullDestPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (IsTransient(ex, cancellationToken) && attempt < MaxAttempts)
                {
                    Trace.TraceWarning($"Transient download error for '{url}' (attempt {attempt}/{MaxAttempts}): {ex.Message}");
                    await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (BenchmarkException)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteTempFile(tempPath);
            throw new BenchmarkDatasetException($"Failed to download '{url}' to '{fullDestPath}': {ex.Message}", ex, fullDestPath);
        }
    }

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ex is HttpRequestException httpEx)
        {
            return httpEx.StatusCode is null ||
                   httpEx.StatusCode == HttpStatusCode.RequestTimeout ||
                   httpEx.StatusCode == HttpStatusCode.TooManyRequests ||
                   (int)httpEx.StatusCode >= 500;
        }

        return ex is IOException or TaskCanceledException;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Failed to delete temporary download file '{tempPath}': {ex.Message}");
        }
    }
}
