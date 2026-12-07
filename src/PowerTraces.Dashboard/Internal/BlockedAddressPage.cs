using System.Net;
using Microsoft.AspNetCore.Http;

namespace PowerTraces.Dashboard.Internal;

/// <summary>What a browser outside <see cref="PowerTracesDashboardSecurityOptions.AllowedNetworks"/>
/// sees on opening the dashboard (when
/// <see cref="PowerTracesDashboardSecurityOptions.ShowBlockedAddressPage"/> is on): its own
/// address, as this server sees it, ready to copy and send to whoever manages the list. A single
/// self-contained page, so none of the dashboard's own files need to be served to that address.</summary>
internal sealed class BlockedAddressPage(string title, string address) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
        httpContext.Response.ContentType = "text/html; charset=utf-8";
        return httpContext.Response.WriteAsync(Render());
    }

    private string Render()
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeAddress = WebUtility.HtmlEncode(address);
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>{{safeTitle}} · Access restricted</title>
            <style>
              :root { color-scheme: light dark; --bg:#f5f6f9; --surface:#fff; --border:#e3e6ed; --text:#151923; --muted:#4f5869; --accent:#4f55e0; --accent-contrast:#fff; --code:#f0f1f5; }
              @media (prefers-color-scheme: dark) { :root { --bg:#0b0d12; --surface:#12151c; --border:#242a36; --text:#e8eaf0; --muted:#a0a8b8; --accent:#8b93ff; --accent-contrast:#0b0d12; --code:#0e1117; } }
              * { box-sizing: border-box; }
              body { margin:0; min-height:100vh; display:flex; align-items:center; justify-content:center; padding:16px; background:var(--bg); color:var(--text); font:14px/1.5 system-ui,-apple-system,"Segoe UI",sans-serif; }
              main { width:100%; max-width:440px; background:var(--surface); border:1px solid var(--border); border-radius:12px; padding:24px; }
              h1 { margin:0 0 4px; font-size:16px; }
              p { margin:0 0 16px; color:var(--muted); font-size:13px; }
              .row { display:flex; gap:8px; }
              code { flex:1; min-width:0; overflow-wrap:anywhere; padding:9px 12px; border:1px solid var(--border); border-radius:8px; background:var(--code); font:600 15px/1.4 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace; }
              button { padding:0 14px; border:0; border-radius:8px; background:var(--accent); color:var(--accent-contrast); font:600 13px system-ui,sans-serif; cursor:pointer; }
            </style>
            </head>
            <body>
            <main>
              <h1>{{safeTitle}} isn't open to this device</h1>
              <p>The dashboard only accepts connections from approved addresses. Send the address below to the person who manages access and ask them to add it.</p>
              <div class="row">
                <code id="address">{{safeAddress}}</code>
                <button type="button" id="copy">Copy</button>
              </div>
            </main>
            <script>
              document.getElementById("copy").addEventListener("click", function () {
                var button = this, text = document.getElementById("address").textContent;
                var done = function () { button.textContent = "Copied"; setTimeout(function () { button.textContent = "Copy"; }, 1500); };
                if (navigator.clipboard) { navigator.clipboard.writeText(text).then(done); }
                else { var r = document.createRange(); r.selectNodeContents(document.getElementById("address")); var s = getSelection(); s.removeAllRanges(); s.addRange(r); document.execCommand("copy"); done(); }
              });
            </script>
            </body>
            </html>
            """;
    }
}
