using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DevAssist.Native;

internal static class WhisperModelDownloader
{
    private const string ModelFileName = "ggml-small.en-q5_1.bin";
    private const string ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.en-q5_1.bin?download=true";
    // SHA-256 checksum published for this official quantized Small English model.
    private const string ExpectedSha256 = "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30";
    private const long MinimumModelBytes = 175L * 1024 * 1024;

    private static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static async Task<string> EnsureModelAsync(Action<string> status)
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InterviewCoder",
            "Models");

        Directory.CreateDirectory(folder);

        var modelPath = Path.Combine(folder, ModelFileName);
        if (File.Exists(modelPath) && await IsValidModelAsync(modelPath))
            return modelPath;

        status("Checking for an existing Whisper Small English model download...");

        // Each download uses a new file, never a shared *.download path.
        // Retry file operations because Windows Defender/indexers can briefly open
        // newly-written large files while scanning them.
        Exception? lastFileError = null;

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var downloadPath = Path.Combine(
                folder,
                $"{ModelFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.download");

            try
            {
                status($"Preparing Whisper Small English model download (attempt {attempt} of 5)...");

                await DownloadToFileAsync(downloadPath, status);

                var downloadedInfo = new FileInfo(downloadPath);
                if (downloadedInfo.Length < MinimumModelBytes)
                    throw new InvalidDataException(
                        $"The Whisper Small English model download was incomplete ({downloadedInfo.Length / (1024d * 1024d):F0} MiB).");

                status("Checking the downloaded Whisper Small English model...");
                if (!await IsValidModelAsync(downloadPath))
                    throw new InvalidDataException(
                        "The Whisper Small English model checksum did not match. The download may have been interrupted; please try again.");

                status("Installing Whisper Small English model. Windows may briefly scan the downloaded file...");
                await MoveWithRetryAsync(downloadPath, modelPath, status);

                if (!await IsValidModelAsync(modelPath))
                    throw new InvalidDataException("The installed Whisper Small English model did not pass checksum verification.");

                status("Whisper Small English model is ready.");
                return modelPath;
            }
            catch (IOException ex) when (attempt < 5)
            {
                lastFileError = ex;
                status($"Windows is temporarily locking the model file. Retrying ({attempt} of 5)...");
                await TryDeleteWithRetryAsync(downloadPath, attempts: 6);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt * 2, 8)));
            }
            finally
            {
                await TryDeleteWithRetryAsync(downloadPath, attempts: 3);
            }
        }

        throw new IOException(
            "Windows kept the Whisper Small English model download locked after five attempts. " +
            "Close other DevAssist instances and temporarily check whether Windows Security or another antivirus is scanning files in " +
            folder + ". Then try again.",
            lastFileError);
    }

    private static async Task DownloadToFileAsync(string downloadPath, Action<string> status)
    {
        using var response = await Http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync();

        // Allow read/delete sharing so indexers and security scanners can inspect
        // the file without blocking the writer's handle.
        await using (var output = new FileStream(
            downloadPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024,
            useAsync: true))
        {
            var buffer = new byte[1024 * 1024];
            long copied = 0;
            var clock = Stopwatch.StartNew();
            int read;

            status("Downloading Whisper Small English model...");

            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read));
                copied += read;

                if (clock.ElapsedMilliseconds >= 350)
                {
                    var mb = copied / (1024d * 1024d);
                    if (totalBytes is > 0)
                    {
                        var totalMb = totalBytes.Value / (1024d * 1024d);
                        var percent = (int)Math.Clamp(copied * 100d / totalBytes.Value, 0, 100);
                        status($"Downloading Whisper Small English model: {percent}% ({mb:F0} / {totalMb:F0} MiB)");
                    }
                    else
                    {
                        status($"Downloading Whisper Small English model: {mb:F0} MiB received");
                    }

                    clock.Restart();
                }
            }

            await output.FlushAsync();
            output.Flush(flushToDisk: true);
        }
    }

    private static async Task MoveWithRetryAsync(string source, string destination, Action<string> status)
    {
        Exception? lastError = null;

        for (var attempt = 1; attempt <= 12; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
                status($"Waiting for Windows to release the model file ({attempt}/12)...");
                await Task.Delay(500);
            }
        }

        throw new IOException(
            "Windows or another background process kept the downloaded model file open, so it could not be installed.",
            lastError);
    }

    private static async Task TryDeleteWithRetryAsync(string path, int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (IOException)
            {
                await Task.Delay(300 * (attempt + 1));
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(300 * (attempt + 1));
            }
        }
    }

    private static async Task<bool> IsValidModelAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MinimumModelBytes)
                return false;

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                1024 * 1024,
                useAsync: true);

            var hash = await SHA256.HashDataAsync(stream);
            return Convert.ToHexString(hash).Equals(ExpectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
