using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Pages;

internal static class CollectorNavigation
{
    private const string ReportPath = "/settings/collector-reports";

    internal static string WithReport(string path, string report) =>
        QueryHelpers.AddQueryString(path, "report", report);

    internal static string Report(string? report, Guid? service)
    {
        if (report is { Length: <= 2048 } && report.StartsWith(ReportPath + "?", StringComparison.Ordinal))
            return report;

        return service is Guid id ? $"{ReportPath}?service={id:D}#reports-heading" : ReportPath;
    }
}
