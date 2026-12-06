using Microsoft.Extensions.Logging;

namespace Missum.App.Services.Company;

internal static partial class CompanyLog
{
    [LoggerMessage(EventId = 7100, Level = LogLevel.Warning, Message = "Unternehmen: {Action} fehlgeschlagen")]
    public static partial void Failed(ILogger logger, string action, Exception exception);

    [LoggerMessage(EventId = 7101, Level = LogLevel.Information, Message = "Unternehmen: {Message}")]
    public static partial void Info(ILogger logger, string message);
}
