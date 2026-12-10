using NightCodeForge.Web.Lifecycle;

namespace NightCodeForge.Web.Tailscale;

/// <summary>Resolves the local Kestrel endpoint to proxy to from configured/bound addresses.</summary>
public static class TailscaleTargetResolver
{
    private static readonly string[] WildcardHosts = ["+", "*", "[::]", "0.0.0.0"];

    /// <summary>
    /// Attempts to pick the endpoint to proxy to without throwing. Plain HTTP is preferred; HTTPS is used only when no HTTP endpoint exists.
    /// </summary>
    public static bool TryResolve(IEnumerable<string> addresses, out TailscaleTarget? target)
    {
        var targets = new List<TailscaleTarget>();
        foreach (var raw in addresses.SelectMany(a => a.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (TryParse(raw, out var parsed))
            {
                targets.Add(parsed);
            }
        }

        target = targets.FirstOrDefault(t => t.Scheme == Uri.UriSchemeHttp) ?? targets.FirstOrDefault();
        return target is not null;
    }

    /// <summary>
    /// Picks the endpoint to proxy to. Plain HTTP is preferred (no certificate hassle); HTTPS is used only when no HTTP endpoint exists.
    /// </summary>
    /// <exception cref="TailscaleServeException">No usable address.</exception>
    public static TailscaleTarget Resolve(IEnumerable<string> addresses)
    {
        if (TryResolve(addresses, out var target) && target is not null)
        {
            return target;
        }

        throw new TailscaleServeException(
            "Unable to determine the local Kestrel port (no usable http/https address bound or configured in 'Urls').");
    }

    private static bool TryParse(string address, out TailscaleTarget target)
    {
        target = null!;
        var normalized = address;
        foreach (var wildcard in WildcardHosts)
        {
            normalized = normalized.Replace($"://{wildcard}:", "://localhost:", StringComparison.Ordinal);
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Port <= 0)
        {
            return false;
        }

        target = new TailscaleTarget(uri.Scheme, uri.Port);
        return true;
    }
}

/// <summary>Maps <c>--tailscale*</c> CLI flags to configuration keys.</summary>
public static class TailscaleCommandLine
{
    public const string EnableFlag = "--tailscale";
    public const string ServiceFlag = "--tailscale-service";
    public const string PortFlag = "--tailscale-port";
    private const string ServiceValueDescription = "service name";
    private const string PortValueDescription = "port value";

    public const string AutoServeConfigKey = $"{TailscaleOptions.SectionName}:{nameof(TailscaleOptions.AutoServe)}";
    public const string ServiceNameConfigKey = $"{TailscaleOptions.SectionName}:{nameof(TailscaleOptions.ServiceName)}";
    public const string ListenPortConfigKey = $"{TailscaleOptions.SectionName}:{nameof(TailscaleOptions.ListenPort)}";

    private static readonly string[] SwitchFlags = [EnableFlag];
    private static readonly string[] ValueFlags = [ServiceFlag, PortFlag];

    public static IReadOnlyDictionary<string, string?> ToConfiguration(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, EnableFlag, StringComparison.OrdinalIgnoreCase))
            {
                values[AutoServeConfigKey] = bool.TrueString;
            }
            else if (HostCommandLineFlagHelper.TryReadFlagValue(args, ref i, ServiceFlag, ServiceValueDescription, out var serviceName))
            {
                values[ServiceNameConfigKey] = serviceName;
                values[AutoServeConfigKey] = bool.TrueString;
            }
            else if (HostCommandLineFlagHelper.TryReadFlagValue(args, ref i, PortFlag, PortValueDescription, out var portValue))
            {
                values[ListenPortConfigKey] = portValue;
            }
        }

        return values;
    }

    public static string[] StripArguments(IReadOnlyList<string> args) =>
        HostCommandLineFlagHelper.StripArguments(args, SwitchFlags, ValueFlags);
}

