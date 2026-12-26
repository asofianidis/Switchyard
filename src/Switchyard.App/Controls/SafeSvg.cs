using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;
using Svg;
using Svg.Model;
using Svg.Skia;

namespace Switchyard.App.Controls;

/// <summary>
/// Reads drawings that nobody vouches for. One that would load something from elsewhere, or that can take long
/// or much memory to draw, is refused. That also refuses some harmless ones, which is fine for an icon.
/// </summary>
public static partial class SafeSvg
{
    const int MostElements = 5000, MostDepth = 64, MostReferences = 64, MostImages = 4, MostImagePixels = 2048;

    /// <summary>Those that scripts and animations need, and those that repeat their content or hand their paint down to it, so that a few can ask for endless work.</summary>
    static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase)
        { "script", "foreignObject", "pattern", "marker", "set", "animate", "animateMotion", "animateTransform", "animateColor" };

    static readonly HashSet<string> Gradients = new(StringComparer.OrdinalIgnoreCase) { "linearGradient", "radialGradient" };

    /// <summary>What is drawn again for each thing that refers to it.</summary>
    static readonly HashSet<string> Reused = new(StringComparer.OrdinalIgnoreCase) { "mask", "clipPath", "filter", "symbol" };

    /// <summary>What refers to another element, also without "url" around it.</summary>
    static readonly HashSet<string> Effects = new(StringComparer.OrdinalIgnoreCase) { "mask", "clip-path", "filter" };

    /// <summary>What style sheets can fetch with, or hide something from this check with.</summary>
    [GeneratedRegex(@"@import|@font-face|\\|/\*|://|(?<![\w-])(?:mask|clip-path|filter)\s*:(?!\s*(?:none|url\())", RegexOptions.IgnoreCase)]
    private static partial Regex Suspicious();

    [GeneratedRegex(@"url\(\s*(?:['""]\s*)?(?<to>[^'"")\s]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"^\s*data:image/(?:png|jpe?g);base64,(?<data>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Embedded();

    /// <summary>The drawing. Null when it is refused; what is no SVG at all throws. Dispose it only after the picture was used.</summary>
    public static SKSvg? Load(byte[] file)
    {
        using var reader = XmlReader.Create(new MemoryStream(file), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true });
        var document = XDocument.Load(reader);
        if (!IsHarmless(document)) return null;
        // What was checked is what is drawn, without the parts that the reader left out.
        using var clean = new MemoryStream();
        document.Save(clean, SaveOptions.DisableFormatting);
        clean.Position = 0;
        var svg = new SKSvg();
        svg.Load(clean, new SvgParameters(null, null) { LoadOptions = new SvgDocumentLoadOptions { ExternalResources = SvgExternalResourcePolicy.SameDocumentAndDataOnly } });
        return svg;
    }

    static bool IsHarmless(XDocument document)
    {
        var elements = document.Descendants().Take(MostElements + 1).ToList();
        if (elements.Count > MostElements || IsTooDeep(document.Root!)) return false;
        // Text can be in several pieces that only together say something.
        if (!IsPlainStyle(document.Root!.Value)) return false;

        var named = elements.SelectMany(e => e.Attributes().Where(a => Is(a, "id")).Select(a => (Id: a.Value.Trim(), Element: e))).ToLookup(n => n.Id, n => n.Element);
        bool IsGradient(string to) => named[to[1..]].ToList() is { Count: > 0 } found && found.All(e => Gradients.Contains(e.Name.LocalName));

        // A style sheet can apply to anything, so it may only refer to what costs nothing.
        if (LinksOf(document.Root!.Value).Any(to => !IsGradient(to))) return false;

        var refers = new HashSet<XElement>();
        var reused = new HashSet<XElement>(elements.Where(e => Reused.Contains(e.Name.LocalName)));
        var (references, images) = (0, 0);
        foreach (var element in elements)
        {
            if (Refused.Contains(element.Name.LocalName)) return false;
            foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                if (attribute.Name.Namespace == XNamespace.Xml && Is(attribute, "base")) return false;
                List<string> targets;
                if (Is(attribute, "href") || Is(attribute, "src"))
                {
                    if (Embedded().Match(attribute.Value) is { Success: true } embedded)
                    {
                        if (++images > MostImages || !IsSmallImage(embedded.Groups["data"].Value)) return false;
                        continue;
                    }
                    targets = [attribute.Value.Trim()];
                }
                else
                {
                    if (Is(attribute, "style") && !IsPlainStyle(attribute.Value)) return false;
                    if (Effects.Contains(attribute.Name.LocalName) && attribute.Value.Trim() is not "none" && !Link().IsMatch(attribute.Value)) return false;
                    targets = [.. LinksOf(attribute.Value)];
                }
                foreach (var to in targets)
                {
                    if (!to.StartsWith('#')) return false;
                    if (IsGradient(to)) continue;
                    if (++references > MostReferences) return false;
                    refers.Add(element);
                    reused.UnionWith(named[to[1..]]);
                }
            }
        }
        // With nothing that refers on inside of what is drawn repeatedly, the work cannot multiply.
        return !refers.Any(e => e.AncestorsAndSelf().Any(reused.Contains));
    }

    static bool Is(XAttribute attribute, string name) => attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    static IEnumerable<string> LinksOf(string text) => Link().Matches(text).Select(m => m.Groups["to"].Value);

    static bool IsPlainStyle(string css) => !Suspicious().IsMatch(css) && LinksOf(css).All(to => to.StartsWith('#'));

    static bool IsTooDeep(XElement root)
    {
        var depth = 0;
        for (var level = root.Elements().ToList(); level.Count > 0; level = [.. level.Elements()]) if (++depth > MostDepth) return true;
        return false;
    }

    static bool IsSmallImage(string base64)
    {
        using var data = SKData.CreateCopy(Convert.FromBase64String(base64));
        using var codec = SKCodec.Create(data);
        return codec is { EncodedFormat: SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg, Info: { Width: <= MostImagePixels, Height: <= MostImagePixels } };
    }
}
