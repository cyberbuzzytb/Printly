using System.Net;
using System.Text;

namespace Printly.Core;

/// <summary>The page at Printly's plain address: which printers are here, and where to go next.</summary>
internal static class HomePage
{
    /// <summary>The look shared by the pages built in code; scan.html, setup.html and settings.html carry the same colors.</summary>
    public const string Style = """
        :root { --bg:#f6f5fa; --card:#fff; --text:#1d1b26; --muted:#6b6880; --line:#e6e3ef; --accent:#0e7490; --ok:#1f9d55; --warn:#b7791f; color-scheme:light dark; }
        @media (prefers-color-scheme:dark) { :root { --bg:#14131a; --card:#1d1b26; --text:#ece9f5; --muted:#9c98ad; --line:#2d2a3a; --accent:#0e9aa7; } }
        * { box-sizing:border-box; }
        body { margin:0 auto; max-width:32em; padding:1.4em 1.1em 3em; font:17px/1.45 system-ui,-apple-system,sans-serif; background:var(--bg); color:var(--text); }
        h1 { font-size:1.4em; margin:0 0 .8em; }
        .card { background:var(--card); border:1px solid var(--line); border-radius:14px; padding:1em 1.1em; margin-bottom:.8em; }
        .hint { color:var(--muted); font-size:.85em; }
        button, .button { display:block; width:100%; text-align:center; text-decoration:none; font:inherit; font-weight:600; padding:.85em; border-radius:12px; border:1px solid var(--accent); background:var(--accent); color:#fff; cursor:pointer; margin-top:.6em; }
        .plain { background:none; color:var(--text); border-color:var(--line); }
        .back { display:inline-block; color:var(--muted); text-decoration:none; font-size:.85em; margin-bottom:.8em; }
        """;

    private const string Logo = """
        <svg width="40" height="40" viewBox="0 0 512 512" aria-hidden="true"><defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#14B8A6"/><stop offset="1" stop-color="#0E7490"/></linearGradient></defs><rect width="512" height="512" rx="116" fill="url(#g)"/><g fill="none" stroke="#fff" stroke-linecap="round" stroke-width="26"><path d="M176 150a112 112 0 0 1 160 0" opacity=".55"/><path d="M212 190a60 60 0 0 1 88 0" opacity=".85"/></g><circle cx="256" cy="228" r="16" fill="#fff"/><rect x="88" y="268" width="336" height="112" rx="30" fill="#fff"/><rect x="148" y="330" width="216" height="22" rx="11" fill="#0E7490"/><path d="M164 341H348V420a20 20 0 0 1-20 20H184a20 20 0 0 1-20-20Z" fill="#fff"/><path d="M196 376H316M196 404H280" stroke="#99F6E4" stroke-width="14" stroke-linecap="round"/><circle cx="380" cy="300" r="11" fill="#FBBF24"/></svg>
        """;

    public static byte[] Render(IEnumerable<SharedPrinter> printers, bool scanning, bool flipWaiting)
    {
        var sb = new StringBuilder("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Printly</title><style>")
            .Append(Style).Append("""

                header { display:flex; align-items:center; gap:.7em; margin-bottom:1em; }
                header h1 { margin:0; }
                h2 { font-size:1.05em; margin:1.4em 0 .6em; }
                .name { font-weight:600; overflow-wrap:anywhere; }
                .dot { display:inline-block; width:.55em; height:.55em; border-radius:50%; background:var(--ok); margin-right:.45em; }
                .dot.warn { background:var(--warn); }
                </style></head><body><header>
                """).Append(Logo).Append("<h1>Printly</h1></header>");
        if (flipWaiting) sb.Append("<div class=\"card\"><div class=\"name\">Your pages need turning over</div><div class=\"hint\">The front sides are printed.</div><a class=\"button\" href=\"/flip\">Continue with the back sides</a></div>");
        sb.Append("<h2>Printers you can use</h2>");
        foreach (var p in printers)
        {
            string status = string.IsNullOrWhiteSpace(p.StatusMessage) ? "Ready" : p.StatusMessage;
            sb.Append("<div class=\"card\"><div class=\"name\">").Append(WebUtility.HtmlEncode(p.Title)).Append("</div><div class=\"hint\"><span class=\"dot")
              .Append(status == "Ready" ? "" : " warn").Append("\"></span>").Append(WebUtility.HtmlEncode(status)).Append("</div></div>");
        }
        sb.Append("<p class=\"hint\">To print, open a photo or document on your phone, choose Print, then pick a printer from this list.</p>");
        if (scanning) sb.Append("<a class=\"button\" href=\"/scan\">Scan a page</a>");
        return Encoding.UTF8.GetBytes(sb.Append("<a class=\"button").Append(scanning ? " plain" : "").Append("\" href=\"/setup\">Help with printing from this phone</a><a class=\"button plain\" href=\"/setup#sheets\">Put several pages on one sheet</a></body></html>").ToString());
    }
}
