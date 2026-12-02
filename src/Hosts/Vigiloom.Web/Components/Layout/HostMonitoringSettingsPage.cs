using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Layout;

public abstract class HostMonitoringSettingsPage : GroupContextPage
{
    [SupplyParameterFromQuery] public int? Hours { get; set; }

    protected string InHostView(string path) => Hours is 24 or 168 or 720
        ? QueryHelpers.AddQueryString(WithDeviceOrigin(path), "hours", Hours.Value.ToString(CultureInfo.InvariantCulture))
        : WithDeviceOrigin(path);
}
