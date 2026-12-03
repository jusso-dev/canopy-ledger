using System.Text.RegularExpressions;

namespace Canopy.Core.Inventory;

public static partial class RuntimeParser
{
    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}")] private static partial Regex LeadingVersion();
    [GeneratedRegex(@"(?:java|jre|jdk)(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)] private static partial Regex JavaSuffix();
    [GeneratedRegex(@"(dotnet-isolated|dotnet|node|python|java|powershell)-?(\d+(?:\.\d+){0,2})", RegexOptions.IgnoreCase)] private static partial Regex FunctionsImageTag();
    [GeneratedRegex(@"(\d{2})[_.](\d{2})")] private static partial Regex UbuntuRelease();
    [GeneratedRegex(@"(20\d{2})")] private static partial Regex WindowsServerRelease();

    public static string NormalizeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var m = LeadingVersion().Match(value.Trim().TrimStart('~', '^', 'v', 'V', '='));
        return m.Success ? m.Value : string.Empty;
    }

    private static string NormalizeJava(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var suffix = JavaSuffix().Match(value);
        var ver = suffix.Success ? suffix.Groups[1].Value : NormalizeVersion(value);
        return ver.StartsWith("1.", StringComparison.Ordinal) && ver.Length > 2 ? ver[2..].Split('.')[0] : ver;
    }

    private static RuntimeRef? Ref(string stack, string version, string raw) =>
        string.IsNullOrEmpty(version) ? null : new RuntimeRef { Stack = stack, Version = version, Raw = raw };

    public static (List<RuntimeRef> Runtimes, string? Image) ParseFxVersion(string? fx)
    {
        var runtimes = new List<RuntimeRef>();
        if (string.IsNullOrWhiteSpace(fx)) return (runtimes, null);

        var raw = fx.Trim();
        var sep = raw.IndexOf('|');
        if (sep <= 0) return (runtimes, null);

        var stack = raw[..sep].Trim().ToUpperInvariant();
        var value = raw[(sep + 1)..].Trim();
        var parsed = stack switch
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

        if (parsed is not null) { runtimes.Add(parsed); return (runtimes, null); }
        if (stack == "DOCKER" && !string.IsNullOrEmpty(value)) { runtimes.AddRange(InferFromImage(value)); return (runtimes, value); }
        return (runtimes, null);
    }

    public static List<RuntimeRef> ParseWindowsSiteConfig(
        string? netFrameworkVersion, string? phpVersion, string? pythonVersion,
        string? nodeVersion, string? javaVersion, string? powerShellVersion, bool isFunctionApp)
    {
        var list = new List<RuntimeRef>();
        void Add(RuntimeRef? r) { if (r is not null && !list.Any(x => x.Stack == r.Stack)) list.Add(r); }

        if (!string.IsNullOrWhiteSpace(phpVersion) && !phpVersion.Equals("off", StringComparison.OrdinalIgnoreCase))
            Add(Ref("php", NormalizeVersion(phpVersion), $"phpVersion={phpVersion}"));
        if (!string.IsNullOrWhiteSpace(pythonVersion)) Add(Ref("python", NormalizeVersion(pythonVersion), $"pythonVersion={pythonVersion}"));
        if (!string.IsNullOrWhiteSpace(nodeVersion)) Add(Ref("nodejs", NormalizeVersion(nodeVersion), $"nodeVersion={nodeVersion}"));
        if (!string.IsNullOrWhiteSpace(javaVersion)) Add(Ref("java", NormalizeJava(javaVersion), $"javaVersion={javaVersion}"));
        if (!string.IsNullOrWhiteSpace(powerShellVersion)) Add(Ref("powershell", NormalizeVersion(powerShellVersion), $"powerShellVersion={powerShellVersion}"));

        var net = NormalizeVersion(netFrameworkVersion);
        if (!string.IsNullOrEmpty(net))
        {
            var major = int.TryParse(net.Split('.')[0], out var m) ? m : 0;
            if (major >= 5) Add(Ref("dotnet", net, $"netFrameworkVersion={netFrameworkVersion}"));
            else if (major == 4 && list.Count == 0 && !isFunctionApp) Add(Ref("dotnetfx", "4.8", $"netFrameworkVersion={netFrameworkVersion}"));
        }
        return list;
    }

    public static RuntimeRef? ParseFlexRuntime(string? name, string? version)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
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

    public static List<RuntimeRef> InferFromImage(string? image)
    {
        var list = new List<RuntimeRef>();
        if (string.IsNullOrWhiteSpace(image)) return list;

        var reference = image.Trim();
        var digestAt = reference.IndexOf('@');
        if (digestAt >= 0) reference = reference[..digestAt];

        var lastSlash = reference.LastIndexOf('/');
        var colon = reference.LastIndexOf(':');
        var tag = colon > lastSlash ? reference[(colon + 1)..] : string.Empty;
        if (string.IsNullOrEmpty(tag) || tag.Equals("latest", StringComparison.OrdinalIgnoreCase)) return list;

        var repo = (colon > lastSlash ? reference[..colon] : reference).ToLowerInvariant();
        var seg = repo[(repo.LastIndexOf('/') + 1)..];

        if (repo.Contains("azure-functions/", StringComparison.Ordinal))
        {
            var m = FunctionsImageTag().Match(tag);
            if (m.Success && ParseFlexRuntime(m.Groups[1].Value, m.Groups[2].Value) is { } parsed)
            {
                parsed.Raw = image;
                list.Add(parsed);
            }
            return list;
        }

        var stack = repo.Contains("/dotnet/", StringComparison.Ordinal) && seg is "aspnet" or "runtime" or "sdk" or "runtime-deps"
            ? "dotnet"
            : seg switch
            {
                "node" => "nodejs", "python" => "python", "php" => "php",
                "openjdk" or "eclipse-temurin" or "jdk" or "jre" or "msopenjdk" or "amazoncorretto" => "java",
                "ruby" => "ruby", "golang" => "go", _ => null
            };

        if (stack is not null && Ref(stack, stack == "java" ? NormalizeJava(tag) : NormalizeVersion(tag), image) is { } r)
            list.Add(r);
        return list;
    }

    public static RuntimeRef? ParseVmImage(string? publisher, string? offer, string? sku)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return null;
        var raw = $"{publisher}:{offer}:{sku}";
        if (publisher.Equals("Canonical", StringComparison.OrdinalIgnoreCase))
        {
            var m = UbuntuRelease().Match(sku ?? string.Empty);
            if (!m.Success) m = UbuntuRelease().Match(offer ?? string.Empty);
            if (m.Success) return Ref("ubuntu", $"{m.Groups[1].Value}.{m.Groups[2].Value}", raw);

            var codename = (offer ?? string.Empty).ToLowerInvariant();
            var ver = codename.Contains("noble") ? "24.04" : codename.Contains("jammy") ? "22.04"
                : codename.Contains("focal") ? "20.04" : codename.Contains("bionic") ? "18.04" : null;
            return ver is null ? null : Ref("ubuntu", ver, raw);
        }

        if (publisher.Equals("MicrosoftWindowsServer", StringComparison.OrdinalIgnoreCase))
        {
            var m = WindowsServerRelease().Match(sku ?? string.Empty);
            return m.Success ? Ref("windows-server", m.Groups[1].Value, raw) : null;
        }
        return null;
    }
}
