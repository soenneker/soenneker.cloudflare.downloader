using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Soenneker.Cloudflare.Downloader.Abstract;
using Soenneker.Cloudflare.Downloader.Requests;
using Soenneker.Cloudflare.Downloader.Results;
using Soenneker.Cloudflare.Downloader.Utils;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Playwrights.Extensions.Stealth;
using Soenneker.Playwrights.Installation.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Cloudflare.Downloader;

/// <inheritdoc cref="ICloudflareDownloader" />
public sealed class CloudflareDownloader : ICloudflareDownloader
{
    private static readonly Action<ILogger, string?, Exception?> _logStartPage =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Starting browser download for {Url}");
    private static readonly Action<ILogger, string?, WaitUntilState, Exception?> _logNavigate =
        LoggerMessage.Define<string?, WaitUntilState>(LogLevel.Debug, default, "Navigating to {Url} with wait strategy {WaitUntil}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string?, Exception?> _logWaitForSelector =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "Waiting for selector {Selector}", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string?, bool, int?, string?, int, Exception?> _logPageComplete =
        LoggerMessage.Define<string?, bool, int?, string?, int>(LogLevel.Information, default, "Completed browser download for {Url}. Success: {Success}, Status: {StatusCode}, FinalUrl: {FinalUrl}, HtmlLength: {HtmlLength}");
    private static readonly Action<ILogger, string?, Exception?> _logPageFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Error downloading page from {Url}");
    private static readonly Action<ILogger, string?, Exception?> _logStartFile =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Starting file download for {Url}");
    private static readonly Action<ILogger, string?, bool, int, int, Exception?> _logFileComplete =
        LoggerMessage.Define<string?, bool, int, int>(LogLevel.Information, default, "Completed file download for {Url}. Success: {Success}, Status: {StatusCode}, Size: {Size}");
    private static readonly Action<ILogger, string?, Exception?> _logFileFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Error downloading file from {Url}");

    private const int _defaultTimeoutMs = 60_000;
    private const int _defaultPostNavigationDelayMs = 250;

    private readonly ILogger<CloudflareDownloader> _logger;
    private readonly IPlaywrightInstallationUtil _playwrightInstallationUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    public CloudflareDownloader(ILogger<CloudflareDownloader> logger, IPlaywrightInstallationUtil playwrightInstallationUtil, IFileUtil fileUtil,
        IDirectoryUtil directoryUtil)
    {
        _logger = logger;
        _playwrightInstallationUtil = playwrightInstallationUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
    }

    public async ValueTask<CloudflareDownloadResult> DownloadPage(CloudflareDownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Url.IsNullOrWhiteSpace())
            throw new ArgumentException("URL cannot be null or whitespace.", nameof(request));

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("URL must be a valid absolute HTTP or HTTPS URL.", nameof(request));
        }

        _logStartPage(_logger, request.Url, null);

        await _playwrightInstallationUtil.EnsureInstalled(cancellationToken)
                                         .NoSync();

        try
        {
            using IPlaywright playwright = await Playwright.CreateAsync()
                                                           .NoSync();

            await using IBrowser browser = await playwright.LaunchStealthChromium()
                                                           .NoSync();

            await using IBrowserContext context = await browser.CreateStealthContext()
                                                               .NoSync();

            IPage page = await context.NewPageAsync()
                                      .NoSync();

            try
            {
                page.SetDefaultNavigationTimeout(request.TimeoutMs);
                page.SetDefaultTimeout(request.TimeoutMs);

                if (_logger.IsEnabled(LogLevel.Debug))
                    _logNavigate(_logger, request.Url, request.WaitUntil, null);

                IResponse? response = await page.GotoAsync(request.Url, new PageGotoOptions
                                                {
                                                    Timeout = request.TimeoutMs,
                                                    WaitUntil = request.WaitUntil
                                                })
                                                .NoSync();

                if (request.PostNavigationDelayMs > 0)
                {
                    await page.WaitForTimeoutAsync(request.PostNavigationDelayMs)
                              .NoSync();
                }

                if (request.WaitForSelector.HasContent())
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logWaitForSelector(_logger, request.WaitForSelector, null);

                    await page.WaitForSelectorAsync(request.WaitForSelector, new PageWaitForSelectorOptions
                              {
                                  Timeout = request.TimeoutMs,
                                  State = request.WaitForSelectorState
                              })
                              .NoSync();
                }

                string html = request.IncludeHtml
                    ? await page.ContentAsync()
                                .NoSync()
                    : string.Empty;

                string text = request.IncludeText
                    ? await page.InnerTextAsync("body")
                                .NoSync()
                    : string.Empty;

                string? title = request.IncludeTitle
                    ? await page.TitleAsync()
                                .NoSync()
                    : null;

                byte[]? screenshot = null;

                if (request.IncludeScreenshot)
                {
                    screenshot = await page.ScreenshotAsync(new PageScreenshotOptions
                                           {
                                               FullPage = request.FullPageScreenshot,
                                               Type = ScreenshotType.Png
                                           })
                                           .NoSync();
                }

                string finalUrl = page.Url;
                int? statusCode = response?.Status;
                bool success = response?.Ok ?? false;
                string? contentType = GetContentType(response);

                _logPageComplete(_logger, request.Url, success, statusCode, finalUrl, html.Length, null);

                return new CloudflareDownloadResult
                {
                    RequestedUrl = request.Url,
                    FinalUrl = finalUrl,
                    Success = success,
                    StatusCode = statusCode,
                    StatusText = response?.StatusText,
                    Title = title,
                    Html = html,
                    Text = text,
                    ContentType = contentType,
                    Screenshot = screenshot,
                    ErrorMessage = null
                };
            }
            finally
            {
                await page.CloseAsync()
                          .NoSync();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logPageFailed(_logger, request.Url, ex);

            return new CloudflareDownloadResult
            {
                RequestedUrl = request.Url,
                FinalUrl = null,
                Success = false,
                StatusCode = null,
                StatusText = null,
                Title = null,
                Html = string.Empty,
                Text = string.Empty,
                ContentType = null,
                Screenshot = null,
                ErrorMessage = ex.Message,
                Exception = ex
            };
        }
    }

    public async ValueTask<string?> DownloadHtml(string url, int timeoutMs = _defaultTimeoutMs, CancellationToken cancellationToken = default)
    {
        CloudflareDownloadResult result = await DownloadPage(new CloudflareDownloadRequest
            {
                Url = url,
                TimeoutMs = timeoutMs,
                IncludeHtml = true,
                IncludeText = false,
                IncludeTitle = false,
                WaitUntil = WaitUntilState.DOMContentLoaded,
                PostNavigationDelayMs = _defaultPostNavigationDelayMs
            }, cancellationToken)
            .NoSync();

        return result.Success ? result.Html : null;
    }

    public async ValueTask<CloudflareFileDownloadResult> DownloadFile(CloudflareFileDownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Url.IsNullOrWhiteSpace())
            throw new ArgumentException("URL cannot be null or whitespace.", nameof(request));

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("URL must be a valid absolute HTTP or HTTPS URL.", nameof(request));
        }

        _logStartFile(_logger, request.Url, null);

        await _playwrightInstallationUtil.EnsureInstalled(cancellationToken)
                                         .NoSync();

        try
        {
            using IPlaywright playwright = await Playwright.CreateAsync()
                                                           .NoSync();

            await using IBrowser browser = await playwright.LaunchStealthChromium()
                                                           .NoSync();

            await using IBrowserContext context = await browser.CreateStealthContext()
                                                               .NoSync();

            IPage page = await context.NewPageAsync()
                                      .NoSync();

            try
            {
                page.SetDefaultNavigationTimeout(request.TimeoutMs);
                page.SetDefaultTimeout(request.TimeoutMs);

                IResponse? response = await page.GotoAsync(request.Url, new PageGotoOptions
                                                {
                                                    Timeout = request.TimeoutMs,
                                                    WaitUntil = WaitUntilState.Load
                                                })
                                                .NoSync();

                if (response == null)
                {
                    return new CloudflareFileDownloadResult
                    {
                        RequestedUrl = request.Url,
                        FinalUrl = page.Url,
                        Success = false,
                        ErrorMessage = "No response received."
                    };
                }

                byte[] body = await response.BodyAsync()
                                            .NoSync();
                string? contentType = GetContentType(response);
                string? suggestedFileName = GetSuggestedFileName(response);

                _logFileComplete(_logger, request.Url, response.Ok, response.Status, body.Length, null);

                var result = new CloudflareFileDownloadResult
                {
                    RequestedUrl = request.Url,
                    FinalUrl = response.Url,
                    Success = response.Ok,
                    StatusCode = response.Status,
                    StatusText = response.StatusText,
                    ContentType = contentType,
                    SuggestedFileName = suggestedFileName,
                    Data = body,
                    ErrorMessage = response.Ok ? null : response.StatusText
                };

                if (response.Ok && body.Length > 0 && !string.IsNullOrWhiteSpace(request.FilePath))
                {
                    string? dir = Path.GetDirectoryName(request.FilePath);

                    if (dir.HasContent())
                        await _directoryUtil.Create(dir, true, cancellationToken)
                                            .NoSync();

                    await _fileUtil.Write(request.FilePath, body, log: true, cancellationToken)
                                   .NoSync();
                }

                return result;
            }
            finally
            {
                await page.CloseAsync()
                          .NoSync();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logFileFailed(_logger, request.Url, ex);

            return new CloudflareFileDownloadResult
            {
                RequestedUrl = request.Url,
                FinalUrl = null,
                Success = false,
                StatusCode = null,
                StatusText = null,
                ContentType = null,
                SuggestedFileName = null,
                Data = null,
                ErrorMessage = ex.Message,
                Exception = ex
            };
        }
    }

    public async ValueTask<string?> DownloadFile(string url, int timeoutMs = _defaultTimeoutMs, CancellationToken cancellationToken = default)
    {
        CloudflareFileDownloadResult result = await DownloadFile(new CloudflareFileDownloadRequest
            {
                Url = url,
                TimeoutMs = timeoutMs
            }, cancellationToken)
            .NoSync();

        if (!result.Success || result.Data == null)
            return null;

        return System.Text.Encoding.UTF8.GetString(result.Data);
    }

    public ValueTask<CloudflareFileDownloadResult> DownloadFileToPath(string url, string filePath, int timeoutMs = _defaultTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        return DownloadFile(new CloudflareFileDownloadRequest
        {
            Url = url,
            TimeoutMs = timeoutMs,
            FilePath = filePath
        }, cancellationToken);
    }

    public async ValueTask<string?> DownloadJson(string url, bool formatted = false, int timeoutMs = _defaultTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        string? json = await DownloadFile(url, timeoutMs, cancellationToken)
            .NoSync();

        if (json == null)
            return null;

        if (!formatted)
            return json;

        try
        {
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
            return JsonUtil.Serialize(document, FormattingJsonContext.Default.JsonDocument);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    public async ValueTask<bool> DownloadJsonToPath(string url, string filePath, bool formatted = false, int timeoutMs = _defaultTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        string? json = await DownloadJson(url, formatted, timeoutMs, cancellationToken)
            .NoSync();

        if (json == null)
            return false;

        string? dir = Path.GetDirectoryName(filePath);

        if (dir.HasContent())
        {
            await _directoryUtil.Create(dir, true, cancellationToken)
                                .NoSync();
        }

        await _fileUtil.Write(filePath, json, log: true, cancellationToken)
                       .NoSync();

        return true;
    }

    private static string? GetContentType(IResponse? response)
    {
        if (response?.Headers == null)
            return null;
        try
        {
            return response.Headers.GetValueOrDefault("content-type");
        }
        catch
        {
            return null;
        }
    }

    private static string? GetSuggestedFileName(IResponse response)
    {
        if (response.Headers == null)
            return null;
        try
        {
            if (!response.Headers.TryGetValue("content-disposition", out string? disposition) || disposition.IsNullOrWhiteSpace())
                return null;

            Match m = ContentDispositionRegex.Filename()
                                             .Match(disposition);
            if (!m.Success)
                return null;

            ReadOnlySpan<char> name = (m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).ValueSpan.Trim();
            return name.IsEmpty ? null : name.ToString();
        }
        catch
        {
            return null;
        }
    }
}
