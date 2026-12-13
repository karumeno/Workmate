using System.Globalization;
using System.Reflection;

namespace Workmate;

internal static class PreviewVersions
{
    internal static readonly string Application =
        typeof(PreviewVersions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    internal static string ForRevision(int revision) =>
        "0.0." + revision.ToString("D3", CultureInfo.InvariantCulture);
}
