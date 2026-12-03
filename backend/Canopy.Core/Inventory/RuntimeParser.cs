using System.Text.RegularExpressions;

namespace Canopy.Core.Inventory;

/// <summary>
/// Parses Azure runtime descriptors (linuxFxVersion, siteConfig version fields, Flex runtime,
/// container image references, VM image references) into normalised <see cref="RuntimeRef"/>s.
/// </summary>
public static partial class RuntimeParser
{
    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}")]
    private static partial Regex LeadingVersion();

    [GeneratedRegex(@"(?:java|jre|jdk)(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex JavaSuffix();

    [GeneratedRegex(@"(dotnet-isolated|dotnet|node|python|java|powershell)-?(\d+(?:\.\d+){0,2})", RegexOptions.IgnoreCase)]
    private static partial Regex FunctionsImageTag();

    [GeneratedRegex(@"(\d{2})[_.](\d{2})")]
    private static partial Regex UbuntuRelease();

    [GeneratedRegex(@"(20\d{2})")]
    private static partial Regex WindowsServerRelease();

    /// <summary>Normalises a version-ish token ("~20", "v8.0", "20-lts", "3.11") to its leading numeric part.</summary>
    public static string NormalizeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim().TrimStart('~', '^', 'v', 'V', '=');
        var match = LeadingVersion().Match(trimmed);
        return match.Success ? match.Value : string.Empty;
    }

    private static string NormalizeJava(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var suffix = JavaSuffix().Match(value);
        var version = suffix.Success ? suffix.Groups[1].Value : NormalizeVersion(value);
        // Legacy "1.8" naming refers to Java 8.
        if (version.StartsWith("1.", StringComparison.Ordinal) && version.Length > 2)
        {
            version = version[2..].Split('.')[0];
        }

        return version;
    }

    private static RuntimeRef? Ref(string stack, string version, string raw) =>
        string.IsNullOrEmpty(version) ? null : new RuntimeRef { Stack = stack, Version = version, Raw = raw };

    /// <summary>
    /// Parses an App Service linuxFxVersion / windowsFxVersion value. Returns runtimes and an optional container image.
    /// </summary>
    public static (List<RuntimeRef> Runtimes, string? Image) ParseFxVersion(string? fx)
    {
        var runtimes = new List<RuntimeRef>();
        if (string.IsNullOrWhiteSpace(fx))
        {
            return (runtimes, null);
        }

        var raw = fx.Trim();
        var sep = raw.IndexOf('|');
        if (sep <= 0)
        {
            return (runtimes, null);
        }

        var stack = raw[..sep].Trim().ToUpperInvariant();
        var value = raw[(sep + 1)..].Trim();
        RuntimeRef? parsed = stack switch
        {
            "DOTNETCORE" or "DOTNET" or "DOTNET-ISOLATED" => Ref("dotnet", NormalizeVersion(value), raw),
            "NODE" => Ref("nodejs", NormalizeVersion(value), raw),
            "PYTHON" => Ref("python", NormalizeVersion(value), raw),
            "PHP" => Ref("php", NormalizeVersion(value), raw),
            "JAVA" or "TOMCAT" or "JBOSSEAP" or "JAVA-SE" => Ref("java", NormalizeJava(value), raw),
            "POWERSHELL" => Ref("powershell", NormalizeVersion(value), raw),
            "RUBY" => Ref("ruby", NormalizeVersion(value), raw),
            "GO" => Ref("go", NormalizeVersion(value), raw),
            _ => null
        };

        if (parsed is not null)
        {
            runtimes.Add(parsed);
            return (runtimes, null);
        }

        if (stack == "DOCKER" && !string.IsNullOrEmpty(value))
        {
            runtimes.AddRange(InferFromImage(value));
            return (runtimes, value);
        }

        return (runtimes, null);
    }

    /// <summary>Windows App Service exposes per-stack version fields in siteConfig rather than a single fx string.</summary>
    public static List<RuntimeRef> ParseWindowsSiteConfig(
        string? netFrameworkVersion,
        string? phpVersion,
        string? pythonVersion,
        string? nodeVersion,
        string? javaVersion,
        string? powerShellVersion,
        bool isFunctionApp)
    {
        var list = new List<RuntimeRef>();

        void Add(RuntimeRef? r)
        {
            if (r is not null && !list.Any(x => x.Stack == r.Stack))
            {
                list.Add(r);
            }
        }

        if (!string.IsNullOrWhiteSpace(phpVersion) && !phpVersion.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            Add(Ref("php", NormalizeVersion(phpVersion), $"phpVersion={phpVersion}"));
        }

        if (!string.IsNullOrWhiteSpace(pythonVersion))
        {
            Add(Ref("python", NormalizeVersion(pythonVersion), $"pythonVersion={pythonVersion}"));
        }

        if (!string.IsNullOrWhiteSpace(nodeVersion))
        {
            Add(Ref("nodejs", NormalizeVersion(nodeVersion), $"nodeVersion={nodeVersion}"));
        }

        if (!string.IsNullOrWhiteSpace(javaVersion))
        {
            Add(Ref("java", NormalizeJava(javaVersion), $"javaVersion={javaVersion}"));
        }

        if (!string.IsNullOrWhiteSpace(powerShellVersion))
        {
            Add(Ref("powershell", NormalizeVersion(powerShellVersion), $"powerShellVersion={powerShellVersion}"));
        }

        var net = NormalizeVersion(netFrameworkVersion);
        if (!string.IsNullOrEmpty(net))
        {
            var major = int.TryParse(net.Split('.')[0], out var m) ? m : 0;
            if (major >= 5)
            {
                Add(Ref("dotnet", net, $"netFrameworkVersion={netFrameworkVersion}"));
            }
            else if (major == 4 && list.Count == 0 && !isFunctionApp)
            {
                // v4.0 is the CLR 4 default on every Windows site; only report it when no other stack is configured.
                Add(Ref("dotnetfx", "4.8", $"netFrameworkVersion={netFrameworkVersion}"));
            }
        }

        return list;
    }

    /// <summary>Flex Consumption function apps declare functionAppConfig.runtime { name, version }.</summary>
    public static RuntimeRef? ParseFlexRuntime(string? name, string? version)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var raw = $"{name}|{version}";
        return name.Trim().ToLowerInvariant() switch
        {
            "dotnet-isolated" or "dotnet" => Ref("dotnet", NormalizeVersion(version), raw),
            "node" => Ref("nodejs", NormalizeVersion(version), raw),
            "python" => Ref("python", NormalizeVersion(version), raw),
            "java" => Ref("java", NormalizeJava(version), raw),
            "powershell" => Ref("powershell", NormalizeVersion(version), raw),
            _ => null
        };
    }

    /// <summary>Infers runtimes from well-known container image names (official language images, MCR .NET and Functions images).</summary>
    public static List<RuntimeRef> InferFromImage(string? image)
    {
        var list = new List<RuntimeRef>();
        if (string.IsNullOrWhiteSpace(image))
        {
            return list;
        }

        var reference = image.Trim();
        var digestAt = reference.IndexOf('@');
        if (digestAt >= 0)
        {
            reference = reference[..digestAt];
        }

        var lastSlash = reference.LastIndexOf('/');
        var colon = reference.LastIndexOf(':');
        var tag = colon > lastSlash ? reference[(colon + 1)..] : string.Empty;
        var repo = (colon > lastSlash ? reference[..colon] : reference).ToLowerInvariant();
        var lastSegment = repo[(repo.LastIndexOf('/') + 1)..];

        if (string.IsNullOrEmpty(tag) || tag.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            return list;
        }

        if (repo.Contains("azure-functions/", StringComparison.Ordinal))
        {
            var m = FunctionsImageTag().Match(tag);
            if (m.Success)
            {
                var parsed = ParseFlexRuntime(m.Groups[1].Value, m.Groups[2].Value);
                if (parsed is not null)
                {
                    parsed.Raw = image;
                    list.Add(parsed);
                }
            }

            return list;
        }

        string? stack = null;
        if (repo.Contains("/dotnet/", StringComparison.Ordinal)
            && lastSegment is "aspnet" or "runtime" or "sdk" or "runtime-deps")
        {
            stack = "dotnet";
        }
        else
        {
            stack = lastSegment switch
            {
                "node" => "nodejs",
                "python" => "python",
                "php" => "php",
                "openjdk" or "eclipse-temurin" or "jdk" or "jre" or "msopenjdk" or "amazoncorretto" => "java",
                "ruby" => "ruby",
                "golang" => "go",
                _ => null
            };
        }

        if (stack is null)
        {
            return list;
        }

        var version = stack == "java" ? NormalizeJava(tag) : NormalizeVersion(tag);
        var r = Ref(stack, version, image);
        if (r is not null)
        {
            list.Add(r);
        }

        return list;
    }

    /// <summary>Maps a VM marketplace image reference to an OS lifecycle stack.</summary>
    public static RuntimeRef? ParseVmImage(string? publisher, string? offer, string? sku)
    {
        if (string.IsNullOrWhiteSpace(publisher))
        {
            return null;
        }

        var raw = $"{publisher}:{offer}:{sku}";
        if (publisher.Equals("Canonical", StringComparison.OrdinalIgnoreCase))
        {
            var match = UbuntuRelease().Match(sku ?? string.Empty);
            if (!match.Success)
            {
                match = UbuntuRelease().Match(offer ?? string.Empty);
            }

            if (!match.Success)
            {
                var codename = (offer ?? string.Empty).ToLowerInvariant();
                var version = codename.Contains("noble") ? "24.04"
                    : codename.Contains("jammy") ? "22.04"
                    : codename.Contains("focal") ? "20.04"
                    : codename.Contains("bionic") ? "18.04"
                    : null;
                return version is null ? null : Ref("ubuntu", version, raw);
            }

            return Ref("ubuntu", $"{match.Groups[1].Value}.{match.Groups[2].Value}", raw);
        }

        if (publisher.Equals("MicrosoftWindowsServer", StringComparison.OrdinalIgnoreCase))
        {
            var match = WindowsServerRelease().Match(sku ?? string.Empty);
            return match.Success ? Ref("windows-server", match.Groups[1].Value, raw) : null;
        }

        return null;
    }
}
