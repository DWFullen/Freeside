using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// The only console format the hosts use (#122): one JSON object per line, for Container Apps to
/// ship to Log Analytics, with the message, the exception, every state value and every scope value
/// passed through <see cref="LogRedactor"/>. Keys (template names) are kept as they are.
/// </summary>
public sealed class RedactingJsonFormatter(IOptionsMonitor<ConsoleFormatterOptions> options) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "freeside-json";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("Timestamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            json.WriteString("Level", logEntry.LogLevel.ToString());
            json.WriteString("Category", logEntry.Category);
            json.WriteNumber("EventId", logEntry.EventId.Id);
            if (logEntry.EventId.Name is { } eventName)
            {
                json.WriteString("EventName", eventName);
            }

            json.WriteString("Message", LogRedactor.Redact(message));
            if (logEntry.Exception is { } exception)
            {
                json.WriteString("Exception", LogRedactor.Redact(exception.ToString()));
            }

            if (logEntry.State is IReadOnlyList<KeyValuePair<string, object?>> state)
            {
                json.WriteStartObject("State");
                foreach (var pair in state)
                {
                    WriteValue(json, pair.Key, pair.Value);
                }

                json.WriteEndObject();
            }

            if (options.CurrentValue.IncludeScopes && scopeProvider is not null)
            {
                json.WriteStartObject("Scopes");
                scopeProvider.ForEachScope(
                    static (scope, writer) =>
                    {
                        if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                        {
                            foreach (var pair in pairs)
                            {
                                WriteValue(writer, pair.Key, pair.Value);
                            }
                        }
                        else if (scope is not null)
                        {
                            writer.WriteString("Scope", LogRedactor.Redact(Convert.ToString(scope, CultureInfo.InvariantCulture)));
                        }
                    },
                    json);
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        textWriter.Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
        textWriter.Write(Environment.NewLine);
    }

    private static void WriteValue(Utf8JsonWriter json, string key, object? value)
    {
        // {OriginalFormat} is the template, which holds no values; keep it for grouping.
        if (key == "{OriginalFormat}")
        {
            json.WriteString(key, value as string);
            return;
        }

        switch (value)
        {
            case null:
                json.WriteNull(key);
                break;
            case bool b:
                json.WriteBoolean(key, b);
                break;
            case int or long or short or byte or uint or ushort:
                json.WriteNumber(key, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            default:
                json.WriteString(key, LogRedactor.Redact(Convert.ToString(value, CultureInfo.InvariantCulture)));
                break;
        }
    }
}

public static class LoggingSetup
{
    /// <summary>
    /// Console logs as redacted JSON lines, and nothing else (#122): the debug and event-log
    /// providers are removed, so no unredacted copy goes anywhere.
    /// </summary>
    public static ILoggingBuilder AddFreesideLogging(this ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        logging.ClearProviders();
        logging.AddConsole(options => options.FormatterName = RedactingJsonFormatter.FormatterName);
        logging.AddConsoleFormatter<RedactingJsonFormatter, ConsoleFormatterOptions>(options =>
        {
            options.IncludeScopes = true;
            options.UseUtcTimestamp = true;
        });
        return logging;
    }
}
