using System.Globalization;
using System.Text;
using QRCoder;

namespace Freeside.Web.Checkout;

/// <summary>
/// Draws a QR code as inline SVG with presentation attributes only, so it renders under the
/// strict CSP with no script, data URI or inline style (#91).
/// </summary>
internal static class QrSvg
{
    public static string Render(string content, string label)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        var size = matrix.Count;
        var path = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (matrix[y][x])
                {
                    path.Append(CultureInfo.InvariantCulture, $"M{x} {y}h1v1h-1z");
                }
            }
        }

        var encodedLabel = System.Net.WebUtility.HtmlEncode(label);
        return $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {size} {size}" width="288" height="288" shape-rendering="crispEdges" role="img" aria-label="{encodedLabel}"><rect width="{size}" height="{size}" fill="#fff"/><path d="{path}" fill="#000"/></svg>""";
    }
}
