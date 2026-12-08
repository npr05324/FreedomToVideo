using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FreedomToVideo.SbomTool;

public sealed class BomComponent
{
    public string Type { get; set; } = "library";
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string License { get; set; } = "NOASSERTION";
    public string? Purl { get; set; }
    public string? Description { get; set; }
    public string? Scope { get; set; }
}

public sealed class BomDocument
{
    public string SpecVersion { get; set; } = "1.5";
    public string SerialNumber { get; set; } = "urn:uuid:" + Guid.NewGuid();
    public int Version { get; set; } = 1;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AppName { get; set; } = "Freedom to Video - Traffic Video Analysis Player";
    public string AppVersion { get; set; } = "1.0.0";
    public string Author { get; set; } = "김현우";
    public string Email { get; set; } = "npr05324@police.go.kr";
    public string Organization { get; set; } = "개인 프로젝트 (소속 기관과 무관)";
    public string License { get; set; } = "GPL-3.0-only";
    public List<BomComponent> Components { get; } = new();

    public void Add(BomComponent component)
    {
        if (string.IsNullOrWhiteSpace(component.Name)) return;
        // Microsoft.AI.DirectML native DLL is explicitly skipped via MSBuild (Windows OS System32 inbox DirectML.dll used instead).
        if (string.Equals(component.Name, "Microsoft.AI.DirectML", StringComparison.OrdinalIgnoreCase)) return;
        BomComponent? existing = Components.FirstOrDefault(c =>
            (string.Equals(c.Name, component.Name, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Version, component.Version, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(component.Purl) &&
             !string.IsNullOrWhiteSpace(c.Purl) &&
             string.Equals(c.Purl, component.Purl, StringComparison.OrdinalIgnoreCase)));
        if (existing is not null)
        {
            if (IsUnassertedLicense(existing.License) && !IsUnassertedLicense(component.License))
                existing.License = component.License;
            if (string.IsNullOrWhiteSpace(existing.Description) && !string.IsNullOrWhiteSpace(component.Description))
                existing.Description = component.Description;
            if (string.IsNullOrWhiteSpace(existing.Purl) && !string.IsNullOrWhiteSpace(component.Purl))
                existing.Purl = component.Purl;
            return;
        }
        Components.Add(component);
    }

    private static bool IsUnassertedLicense(string? license) =>
        string.IsNullOrWhiteSpace(license) ||
        string.Equals(license, "NOASSERTION", StringComparison.OrdinalIgnoreCase);
}

public static class BomJsonWriter
{
    public static void Write(BomDocument bom, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("bomFormat", "CycloneDX");
        writer.WriteString("specVersion", bom.SpecVersion);
        writer.WriteString("serialNumber", bom.SerialNumber);
        writer.WriteNumber("version", bom.Version);

        writer.WriteStartObject("metadata");
        writer.WriteString("timestamp", bom.Timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        writer.WriteStartObject("tools");
        writer.WriteStartArray("components");
        writer.WriteStartObject();
        writer.WriteString("type", "application");
        writer.WriteString("name", "FreedomToVideo.SbomTool");
        writer.WriteString("version", bom.AppVersion);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteStartObject("component");
        writer.WriteString("type", "application");
        writer.WriteString("name", bom.AppName);
        writer.WriteString("version", bom.AppVersion);
        writer.WriteString("purl", "pkg:generic/freedom-to-video@" + bom.AppVersion);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteStartArray("components");
        foreach (BomComponent component in bom.Components)
        {
            writer.WriteStartObject();
            writer.WriteString("type", component.Type);
            writer.WriteString("name", component.Name);
            writer.WriteString("version", component.Version);
            if (!string.IsNullOrWhiteSpace(component.Purl))
                writer.WriteString("purl", component.Purl);
            if (!string.IsNullOrWhiteSpace(component.Description))
                writer.WriteString("description", component.Description);
            if (!string.IsNullOrWhiteSpace(component.Scope))
                writer.WriteString("scope", component.Scope);
            writer.WriteStartArray("licenses");
            writer.WriteStartObject();
            writer.WriteStartObject("license");
            if (component.License.Contains(' ') || component.License.Contains("NOASSERTION"))
                writer.WriteString("name", component.License);
            else
                writer.WriteString("id", component.License);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }
}

public static class BomXmlWriter
{
    private const string Ns = "http://cyclonedx.org/schema/bom/1.5";

    public static void Write(BomDocument bom, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var settings = new System.Xml.XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false
        };
        using var writer = System.Xml.XmlWriter.Create(path, settings);
        writer.WriteStartDocument();
        writer.WriteStartElement("bom", Ns);
        writer.WriteAttributeString("version", bom.Version.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("serialNumber", bom.SerialNumber);

        writer.WriteStartElement("metadata", Ns);
        writer.WriteElementString("timestamp", Ns, bom.Timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        writer.WriteStartElement("component", Ns);
        writer.WriteAttributeString("type", "application");
        writer.WriteElementString("name", Ns, bom.AppName);
        writer.WriteElementString("version", Ns, bom.AppVersion);
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("components", Ns);
        foreach (BomComponent component in bom.Components)
        {
            writer.WriteStartElement("component", Ns);
            writer.WriteAttributeString("type", component.Type);
            writer.WriteElementString("name", Ns, component.Name);
            writer.WriteElementString("version", Ns, component.Version);
            if (!string.IsNullOrWhiteSpace(component.Purl))
                writer.WriteElementString("purl", Ns, component.Purl);
            writer.WriteStartElement("licenses", Ns);
            writer.WriteStartElement("license", Ns);
            if (component.License.Contains(' ') || component.License == "NOASSERTION")
                writer.WriteElementString("name", Ns, component.License);
            else
                writer.WriteElementString("id", Ns, component.License);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }
}

public static class BomReader
{
    public static void MergeCycloneDx(BomDocument bom, string jsonPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        if (!doc.RootElement.TryGetProperty("components", out JsonElement components)) return;
        foreach (JsonElement item in components.EnumerateArray())
        {
            string name = item.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
            string version = item.TryGetProperty("version", out JsonElement v) ? v.GetString() ?? "" : "";
            string purl = item.TryGetProperty("purl", out JsonElement p) ? p.GetString() ?? "" : "";
            string license = "NOASSERTION";
            if (item.TryGetProperty("licenses", out JsonElement licenses) && licenses.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement l in licenses.EnumerateArray())
                {
                    if (l.TryGetProperty("license", out JsonElement lic))
                    {
                        if (lic.TryGetProperty("id", out JsonElement id)) license = id.GetString() ?? license;
                        else if (lic.TryGetProperty("name", out JsonElement ln)) license = ln.GetString() ?? license;
                    }
                }
            }
            bom.Add(new BomComponent
            {
                Type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "library" : "library",
                Name = name,
                Version = version,
                License = license,
                Purl = string.IsNullOrWhiteSpace(purl) ? null : purl
            });
        }
    }
}

public static class AssetsReader
{
    public static void AddNuGetPackages(BomDocument bom, string assetsPath, string? architecture)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
        if (!doc.RootElement.TryGetProperty("targets", out JsonElement targets)) return;
        var selectedTargets = targets.EnumerateObject()
            .Where(target => architecture is null || target.Name.EndsWith($"/win-{architecture}", StringComparison.Ordinal))
            .ToArray();
        if (selectedTargets.Length == 0 && architecture is not null)
            throw new InvalidDataException($"No win-{architecture} target in {assetsPath}.");
        foreach (JsonProperty target in selectedTargets)
        {
            foreach (JsonProperty package in target.Value.EnumerateObject())
            {
                if (!package.Value.TryGetProperty("type", out JsonElement type) || type.GetString() != "package") continue;
                string key = package.Name;
                int slash = key.IndexOf('/');
                string name = slash > 0 ? key[..slash] : key;
                string version = slash > 0 ? key[(slash + 1)..] : "";
                bom.Add(new BomComponent
                {
                    Type = "library",
                    Name = name,
                    Version = version,
                    License = "NOASSERTION",
                    Purl = $"pkg:nuget/{Uri.EscapeDataString(name)}@{Uri.EscapeDataString(version)}",
                    Scope = "required"
                });
            }
        }
    }
}

public static class NativeManifestReader
{
    public static void AddNative(BomDocument bom, string manifestPath, string? architecture)
    {
        if (!File.Exists(manifestPath)) return;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (!doc.RootElement.TryGetProperty("components", out JsonElement components)) return;
        foreach (JsonElement item in components.EnumerateArray())
        {
            if (architecture is not null && item.TryGetProperty("architecture", out JsonElement componentArchitecture)
                && componentArchitecture.GetString() != architecture)
                continue;

            bom.Add(new BomComponent
            {
                Type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "library" : "library",
                Name = item.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                Version = item.TryGetProperty("version", out JsonElement v) ? v.GetString() ?? "" : "",
                License = item.TryGetProperty("license", out JsonElement l) ? l.GetString() ?? "NOASSERTION" : "NOASSERTION",
                Purl = item.TryGetProperty("purl", out JsonElement p) ? p.GetString() : null,
                Description = item.TryGetProperty("description", out JsonElement d) ? d.GetString() : null,
                Scope = "required"
            });
        }
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            var options = Parse(args);
            if (options.ContainsKey("help"))
            {
                Console.WriteLine(Usage);
                return 0;
            }

            string version = options.GetValueOrDefault("version", "1.0.0");
            string? architecture = options.GetValueOrDefault("architecture");
            if (architecture is not (null or "x86" or "x64"))
                throw new ArgumentException("Architecture must be x86 or x64.");

            var bom = new BomDocument { AppVersion = version };
            if (architecture is not null)
                bom.AppName += $" ({architecture})";

            NativeManifestReader.AddNative(bom, options.GetValueOrDefault("native", "build/native-dependencies.json"), architecture);

            if (options.TryGetValue("input", out string? input) && File.Exists(input))
                BomReader.MergeCycloneDx(bom, input);

            if (options.TryGetValue("assets", out string? assets) && File.Exists(assets))
                AssetsReader.AddNuGetPackages(bom, assets, architecture);

            string jsonPath = options.GetValueOrDefault("json", "artifacts/sbom/sbom.json");
            string xmlPath = options.GetValueOrDefault("xml", "artifacts/sbom/sbom.xml");
            string pdfPath = options.GetValueOrDefault("output", "artifacts/sbom/SBOM_Report_영상에자유를.pdf");

            bom.Components.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            BomJsonWriter.Write(bom, jsonPath);
            BomXmlWriter.Write(bom, xmlPath);
            SbomPdfGenerator.Generate(bom, pdfPath);

            Console.WriteLine($"SBOM JSON : {Path.GetFullPath(jsonPath)}");
            Console.WriteLine($"SBOM XML  : {Path.GetFullPath(xmlPath)}");
            Console.WriteLine($"SBOM PDF  : {Path.GetFullPath(pdfPath)}");
            Console.WriteLine($"Components: {bom.Components.Count}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SBOM generation failed: " + ex);
            return 1;
        }
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) continue;
            string key = a[2..];
            if (key is "help" or "generate" or "fallback")
            {
                result[key] = "true";
                continue;
            }
            if (i + 1 < args.Length)
            {
                result[key] = args[++i];
            }
        }
        return result;
    }

    private const string Usage =
        "FreedomToVideo.SbomTool\n" +
        "  --assets <project.assets.json>  NuGet dependency graph\n" +
        "  --architecture <x86|x64>       Windows target architecture\n" +
        "  --native <native-dependencies.json>  Native SDK manifest\n" +
        "  --input <bom.json>              Optional CycloneDX JSON to merge\n" +
        "  --json <sbom.json>              Output CycloneDX 1.5 JSON\n" +
        "  --xml <sbom.xml>                Output CycloneDX 1.5 XML\n" +
        "  --output <report.pdf>           Output PDF report\n" +
        "  --version <1.0.0>";
}
