using System.Net;
using System.Text;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class WebBlockPage
{
    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(WebBlockPage).Assembly.GetManifestResourceStream("SLC.WebBlock.html")
            ?? throw new InvalidOperationException("Missing SLC.WebBlock.html");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private readonly Dictionary<string, Uri> links = new(StringComparer.Ordinal);
    public string Title { get; }
    public string Message { get; }
    public string Html { get; }

    public WebBlockPage(AccessSettings settings, string? domain, Guid? browserRevision = null)
    {
        (Title, Message) = settings.Web switch
        {
            AccessMode.BlockListed => ("ไม่อนุญาตให้เข้าเว็บไซต์นี้", "เว็บไซต์นี้อยู่ในรายการที่ผู้ดูแลบล็อก กรุณาเลือกแท็บอื่นหรือเปิดเว็บไซต์ที่อนุญาต"),
            AccessMode.AllowOnly => ("อนุญาตเฉพาะเว็บไซต์ในรายการนี้เท่านั้น", "เลือกเว็บไซต์ด้านล่างเพื่อเปิดในเบราว์เซอร์ หรือเปลี่ยนไปยังแท็บที่ได้รับอนุญาต"),
            AccessMode.BlockAll => ("ปิดการเข้าเว็บไซต์ทั้งหมด", "ผู้ดูแลปิดการเข้าเว็บชั่วคราว โปรดรอจนกว่าจะได้รับอนุญาต"),
            AccessMode.Open when browserRevision != null => ("เปิดให้เข้าเว็บไซต์แล้ว", "กดย้อนกลับในเบราว์เซอร์เพื่อกลับไปยังเว็บไซต์เดิม"),
            _ => throw new ArgumentException("No active web restriction", nameof(settings))
        };
        var content = new StringBuilder();
        content.Append("<h1>").Append(Title).Append("</h1>");
        if (settings.Web is AccessMode.BlockListed or AccessMode.AllowOnly && domain is not null)
            content.Append("<bdi>").Append(WebUtility.HtmlEncode(domain)).Append("</bdi>");
        if (settings.Web == AccessMode.AllowOnly)
        {
            var items = new StringBuilder();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pageId = Guid.NewGuid().ToString("N");
            foreach (var entry in settings.WebList(AccessMode.AllowOnly))
            {
                if (AccessSettings.WebsiteLink(entry) is not { } uri || !settings.AllowsWeb(uri) ||
                    !seen.Add(uri.AbsoluteUri)) continue;
                // Bind each link to this particular page, even if the list changes while it's loading.
                var key = $"https://slc.invalid/{pageId}/{links.Count}";
                links.Add(key, uri);
                var label = uri.Authority + (uri.AbsolutePath == "/" ? "" : uri.AbsolutePath);
                var href = browserRevision is null ? key : WebUtility.HtmlEncode(uri.AbsoluteUri);
                items.Append("<a rel=\"noreferrer\" href=\"").Append(href).Append("\"><span>")
                    .Append(WebUtility.HtmlEncode(label)).Append("</span><strong aria-hidden=\"true\">↗</strong></a>");
            }
            if (links.Count == 0) Message = "ขณะนี้ยังไม่มีเว็บไซต์ที่อนุญาต กรุณาติดต่อผู้ดูแล";
            content.Append("<p>").Append(Message).Append("</p>");
            if (links.Count > 0) content.Append("<nav aria-label=\"เว็บไซต์ที่อนุญาต\">").Append(items).Append("</nav>");
        }
        else content.Append("<p>").Append(Message).Append("</p>");
        var template = Template.Value;
        if (browserRevision != null)
        {
            // Only the loopback version polls for a new policy. No third-party resources.
            var nonce = Guid.NewGuid().ToString("N");
            template = template.Replace("การเข้าเว็บไซต์ | SLC LabLink", Title + " | SLC LabLink");
            template = template.Replace("default-src 'none';", $"default-src 'none'; connect-src 'self'; script-src 'nonce-{nonce}';");
            content.Append($$"""
                <script nonce="{{nonce}}">
                async function checkRule() {
                    try {
                        const response = await fetch(location.pathname, { method: 'HEAD', cache: 'no-store' });
                        if (response.ok && response.headers.get('X-SLC-Revision') !== '{{browserRevision:N}}') {
                            location.reload();
                            return;
                        }
                    } catch {}
                    setTimeout(checkRule, document.hidden ? 10000 : 1500);
                }
                setTimeout(checkRule, 1500);
                </script>
                """);
        }
        Html = template.Replace("<!--notice-->", content.ToString(), StringComparison.Ordinal);
    }

    public Uri? Destination(string key) => links.GetValueOrDefault(key);
}
