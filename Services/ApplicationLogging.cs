using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;
using System.IO;

namespace WinUIMusicPlayer.Services;

internal static class ApplicationLogging
{
    internal static void Configure(ILoggingBuilder logging, Serilog.ILogger logger)
    {
        logging.ClearProviders();
        // AddSerilog installs a provider-wide Trace rule that overrides the host's category filters.
        // Use the host's Logging:LogLevel settings for both default and per-category thresholds.
        logging.AddProvider(new SerilogLoggerProvider(logger));
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft", LogLevel.Warning);
        logging.AddFilter("System", LogLevel.Warning);
    }

    internal static Serilog.Core.Logger CreateFileLogger(string logDirectory, string analysisFailureCategory)
    {
        bool IsAnalysisFailure(LogEvent entry) =>
            entry.Properties.TryGetValue("SourceContext", out var context) &&
            context is ScalarValue { Value: string category } && category == analysisFailureCategory;

        Directory.CreateDirectory(logDirectory);
        // Both stages must pass through Trace/Debug when enabled for a category by the host.
        return new LoggerConfiguration()
            .MinimumLevel.Verbose()
            // Legacy components use Serilog.Log directly, without an ILogger<T> category.
            .Enrich.WithProperty("SourceContext", "Serilog")
            .WriteTo.Logger(config => config.MinimumLevel.Verbose().Filter.ByExcluding(IsAnalysisFailure).WriteTo.File(
                Path.Combine(logDirectory, "WinUIMusicPlayer-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 16 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}"))
            .WriteTo.Logger(config => config.Filter.ByIncludingOnly(IsAnalysisFailure).WriteTo.File(
                Path.Combine(logDirectory, "AudioAnalysisFailures-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 2 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}"))
            .CreateLogger();
    }
}
