using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

public static partial class DocumentExtraction
{
    private static Task ReadPdfAsync(string path, Stream stream, PassageCollector passages)
    {
        Span<byte> header = stackalloc byte[1_024];
        var length = stream.ReadAtLeast(header, header.Length, false);
        if (header[..length].IndexOf("%PDF-"u8) < 0)
            throw new InvalidDataException("This PDF is invalid. Open it in a PDF reader and save a fresh copy.");
        return RunWindowsOcrAsync(path, pdf: true, passages);
    }

    private static Task ReadImagesAsync(string path, PassageCollector passages) =>
        RunWindowsOcrAsync(path, pdf: false, passages);

    private static async Task RunWindowsOcrAsync(string path, bool pdf, PassageCollector passages)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsOcrWorker)) })
            start.ArgumentList.Add(argument);

        // Windows PowerShell supplies the WinRT projection on inbox desktop Windows.
        // The script is fixed. The snapshot path travels as data and is never interpolated into a command.
        start.Environment["ARCANUM_OCR_PATH"] = Path.GetFullPath(path);
        start.Environment["ARCANUM_OCR_FORMAT"] = pdf ? "pdf" : "image";
        start.Environment["ARCANUM_OCR_MAX_PAGES"] = MaxOcrPages.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var worker = new Process { StartInfo = start };
        try
        {
            worker.Start();
        }
        catch (Win32Exception error)
        {
            throw new InvalidDataException("The local Windows OCR worker could not start.", error);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(passages.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var diagnostics = DiscardDiagnosticsAsync(worker.StandardError, timeout.Token);
        var completed = false;
        try
        {
            while (await worker.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                using var response = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 4 });
                var message = response.RootElement;
                switch (message.GetProperty("Kind").GetString())
                {
                    case "page":
                        var page = message.GetProperty("Page").GetInt32();
                        if (page < 1 || page > MaxOcrPages)
                            throw new InvalidDataException("The OCR worker returned an invalid page number.");
                        var locator = pdf ? $"Page {page} · OCR" : $"Image {page} · OCR";
                        passages.Add(locator, message.GetProperty("Text").GetString() ?? "");
                        break;
                    case "language":
                        throw new InvalidDataException("No Windows OCR language is available. Install an OCR language in Windows Settings and retry.");
                    case "limit":
                        throw new InvalidDataException($"The OCR worker supports up to {MaxOcrPages} pages or image frames per source.");
                    case "encrypted":
                        throw new InvalidDataException("This PDF is encrypted. Save an unencrypted copy and retry.");
                    case "unreadable":
                        throw new InvalidDataException(pdf
                            ? "Windows could not rasterize or read this PDF. It may be invalid or password protected."
                            : "Windows could not decode or read this image. Open it in an image viewer and save a fresh copy.");
                    case "unavailable":
                        throw new InvalidDataException("Windows OCR is unavailable on this PC.");
                    case "complete":
                        completed = true;
                        break;
                    default:
                        throw new InvalidDataException("The local Windows OCR worker returned an unexpected result.");
                }
            }
            await worker.WaitForExitAsync(timeout.Token);
            if (!completed || worker.ExitCode != 0)
                throw new InvalidDataException("Local Windows OCR did not finish. Try a smaller or clearer source.");
        }
        catch (OperationCanceledException) when (!passages.Token.IsCancellationRequested)
        {
            throw new InvalidDataException("Local Windows OCR took too long. Split the source into smaller sections and retry.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("The local Windows OCR worker returned an invalid result.", error);
        }
        finally
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (worker.HasExited) { }
                await worker.WaitForExitAsync(CancellationToken.None);
            }
            timeout.Cancel();
            try { await diagnostics; }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task DiscardDiagnosticsAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[1_024];
        while (await reader.ReadAsync(buffer.AsMemory(), token) > 0) { }
    }

    private const string WindowsOcrWorker = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

        function Send([string] $kind, [int] $page = 0, [string] $text = '') {
            [Console]::WriteLine((ConvertTo-Json -Compress -InputObject @{ Kind = $kind; Page = $page; Text = $text }))
        }

        try {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
            $script:asOperation = ($methods | Where-Object {
                $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
                    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
            })[0]
            $script:asAction = ($methods | Where-Object {
                $_.Name -eq 'AsTask' -and -not $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
                    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction'
            })[0]
            $script:bitmapType = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $script:decoderType = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $script:resultType = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
            $engineType = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
            $engine = $engineType::TryCreateFromUserProfileLanguages()
            if ($null -eq $engine) {
                $language = $engineType::AvailableRecognizerLanguages | Select-Object -First 1
                if ($null -ne $language) { $engine = $engineType::TryCreateFromLanguage($language) }
            }
            if ($null -eq $engine) { Send 'language'; exit 0 }
            $script:dimension = [Math]::Min(2400, $engineType::MaxImageDimension)
        } catch {
            Send 'unavailable'
            exit 0
        }

        function Await-Result($operation, [Type] $resultType) {
            $task = $script:asOperation.MakeGenericMethod($resultType).Invoke($null, @($operation))
            return $task.GetAwaiter().GetResult()
        }

        function Read-Frame($frame, [int] $page) {
            $transform = [Windows.Graphics.Imaging.BitmapTransform, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::new()
            $width = [int64]$frame.OrientedPixelWidth
            $height = [int64]$frame.OrientedPixelHeight
            if ($width -le 0 -or $height -le 0 -or $width -gt 12000 -or $height -gt 12000 -or ($width * $height) -gt 40000000) {
                throw 'Image dimensions exceed the local decoder limits.'
            }
            $scale = [Math]::Min(1.0, $script:dimension / [double][Math]::Max($width, $height))
            $transform.ScaledWidth = [uint32][Math]::Max(1, [Math]::Floor($width * $scale))
            $transform.ScaledHeight = [uint32][Math]::Max(1, [Math]::Floor($height * $scale))
            $mode = [Windows.Graphics.Imaging.BitmapPixelFormat, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::Bgra8
            $alpha = [Windows.Graphics.Imaging.BitmapAlphaMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::Ignore
            $orientation = [Windows.Graphics.Imaging.ExifOrientationMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::RespectExifOrientation
            $color = [Windows.Graphics.Imaging.ColorManagementMode, Windows.Graphics.Imaging, ContentType=WindowsRuntime]::DoNotColorManage
            $bitmap = Await-Result ($frame.GetSoftwareBitmapAsync($mode, $alpha, $transform, $orientation, $color)) $script:bitmapType
            try {
                $result = Await-Result ($engine.RecognizeAsync($bitmap)) $script:resultType
                $lines = foreach ($line in $result.Lines) { $line.Text }
                Send 'page' $page ($lines -join "`n")
            } finally { $bitmap.Dispose() }
        }

        $source = $null
        $file = $null
        try {
            $file = [System.IO.File]::OpenRead($env:ARCANUM_OCR_PATH)
            $source = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($file)
            $maximumPages = [int]$env:ARCANUM_OCR_MAX_PAGES
            if ($env:ARCANUM_OCR_FORMAT -eq 'pdf') {
                $pdfType = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
                $document = Await-Result ($pdfType::LoadFromStreamAsync($source)) $pdfType
                if ($document.IsPasswordProtected) { Send 'encrypted'; exit 0 }
                if ($document.PageCount -gt $maximumPages) { Send 'limit'; exit 0 }
                for ($index = 0; $index -lt $document.PageCount; $index++) {
                    $page = $document.GetPage([uint32]$index)
                    $raster = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]::new()
                    try {
                        $options = [Windows.Data.Pdf.PdfPageRenderOptions, Windows.Data.Pdf, ContentType=WindowsRuntime]::new()
                        $longest = [Math]::Max($page.Size.Width, $page.Size.Height)
                        if ($longest -le 0) { throw 'Invalid PDF page dimensions.' }
                        # Windows may scale these dimensions with the display DPI.
                        $rasterDimension = [Math]::Min(1500, $script:dimension)
                        $options.DestinationWidth = [uint32][Math]::Max(1, [Math]::Floor($page.Size.Width * $rasterDimension / $longest))
                        $options.DestinationHeight = [uint32][Math]::Max(1, [Math]::Floor($page.Size.Height * $rasterDimension / $longest))
                        $task = $script:asAction.Invoke($null, @($page.RenderToStreamAsync($raster, $options)))
                        $null = $task.GetAwaiter().GetResult()
                        $raster.Seek(0)
                        $decoder = Await-Result ($script:decoderType::CreateAsync($raster)) $script:decoderType
                        $frameType = [Windows.Graphics.Imaging.BitmapFrame, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
                        $frame = Await-Result ($decoder.GetFrameAsync([uint32]0)) $frameType
                        Read-Frame $frame ($index + 1)
                    } finally { $raster.Dispose(); $page.Dispose() }
                }
            } else {
                $decoder = Await-Result ($script:decoderType::CreateAsync($source)) $script:decoderType
                if ($decoder.FrameCount -gt $maximumPages) { Send 'limit'; exit 0 }
                $frameType = [Windows.Graphics.Imaging.BitmapFrame, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
                for ($index = 0; $index -lt $decoder.FrameCount; $index++) {
                    $frame = Await-Result ($decoder.GetFrameAsync([uint32]$index)) $frameType
                    Read-Frame $frame ($index + 1)
                }
            }
            Send 'complete'
        } catch {
            if ($_.Exception.ToString().Contains('0x8007052B')) { Send 'encrypted' }
            else { Send 'unreadable' }
        } finally {
            if ($null -ne $source) { $source.Dispose() }
            if ($null -ne $file) { $file.Dispose() }
        }
        """;
}
