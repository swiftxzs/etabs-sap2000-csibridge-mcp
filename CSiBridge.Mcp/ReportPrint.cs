using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Net;
using System.Text;

namespace CSiBridge.Mcp;

internal static class ReportPrint
{
    // Use a private, disposable browser profile. Never inherit the MCP stdio streams.
    internal static bool TryPrint(string path, string html)
    {
        foreach (var browser in Browsers().Where(File.Exists))
        {
            var temp = Directory.CreateTempSubdirectory("csix-print-");
            try
            {
                string input = Path.Combine(temp.FullName, "print.html");
                string output = Path.Combine(temp.FullName, "print.pdf");
                File.WriteAllText(input, html);
                var start = new ProcessStartInfo(browser)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                    ArgumentList =
                    {
                        "--headless", "--no-first-run", "--no-default-browser-check", "--disable-extensions",
                        "--disable-background-networking", "--disable-sync", "--no-pdf-header-footer",
                        "--user-data-dir=" + Path.Combine(temp.FullName, "profile"),
                        "--print-to-pdf=" + output, new Uri(input).AbsoluteUri
                    }
                };
                using var process = Process.Start(start)!;
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(30000))
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                    continue;
                }
                if (process.ExitCode != 0 || !File.Exists(output)) continue;
                using (var file = File.OpenRead(output))
                {
                    Span<byte> buffer = new byte[32];
                    if (file.Length < 512) continue;
                    file.ReadExactly(buffer);
                    if (!buffer.StartsWith("%PDF-"u8)) continue;
                    file.Seek(-buffer.Length, SeekOrigin.End);
                    file.ReadExactly(buffer);
                    if (buffer.IndexOf("%%EOF"u8) < 0) continue;
                }
                File.Copy(output, path);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.Error.WriteLine($"PDF printing failed in {Path.GetFileName(browser)}: {e.Message}");
            }
            finally
            {
                try { temp.Delete(true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Console.Error.WriteLine($"Could not remove print profile: {e.Message}"); }
            }
        }
        return false;
    }

    static IEnumerable<string> Browsers()
    {
        foreach (var app in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" })
            foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
                yield return Path.Combine(Environment.GetFolderPath(root), app);
    }

    internal static string Paper(JsonObject? options) => (string?)options?["paper"] switch
    {
        "Letter" => "Letter", "A3" => "A3", null or "A4" => "A4",
        _ => throw new ArgumentException("Unsupported paper size")
    };

    internal static string Layout(string title, List<string[]> rows, string? svg, bool verification, JsonObject? options = null)
    {
        static string H(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder("""
            <!doctype html><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <style>
            @media screen { body { max-width:1200px; padding:32px; margin:auto!important } nav { margin-bottom:20px } }
            .cover { break-after:page; padding:30mm 0; border-top:8px solid #127b82 }
            @page {
              size: A4 landscape; margin: 15mm 13mm 14mm;
              @top-left { content: "CSIX    /    ENGINEERING"; font: bold 8pt "Segoe UI"; color:#126b76 }
              @bottom-left { content: "Listed checks only"; font: 8pt "Segoe UI"; color:#49667a }
              @bottom-right { content: counter(page) "   /   " counter(pages); font: 8pt "Segoe UI"; color:#49667a }
            }
            * { print-color-adjust:exact; -webkit-print-color-adjust:exact; box-sizing:border-box }
            body { margin:0; font:10pt/1.35 "Segoe UI",sans-serif; color:#17334d; overflow-wrap:anywhere }
            header { border-top:3px solid #127b82; padding:9px 0; break-after:avoid }
            h1 { margin:0 0 5px; font-size:20pt }
            h2 { color:#16616c; font-size:12pt; margin:10px 0 5px; break-after:avoid }
            aside { color:#425f73; font-size:9pt; margin:5px 0 }
            span { display:inline-block; padding:2px 7px; background:#edf2f6; border-radius:4px; font-weight:600; margin-right:4px }
            .ok,.matched { background:#d5f3e5; color:#11583e }
            .attention,.unverified,.provisional { background:#ffedbe; color:#754400 }
            .failed,.mismatched { background:#fce1de; color:#942c2c }
            section { display:flex; gap:14px; margin-bottom:10px; break-inside:avoid }
            section div { flex:1; min-width:0 }
            figure { margin:0; width:51% }
            svg { display:block; width:100%; height:auto }
            table { width:100%; border-collapse:collapse; margin-bottom:8px; font-variant-numeric:tabular-nums }
            tr { break-inside:avoid }
            th,td { border:1px solid #cbd9e2; padding:5px 7px; text-align:left; vertical-align:top; white-space:pre-wrap }
            th { background:#193b57; color:white; font-weight:600 }
            tbody tr:nth-child(even),.meta td:first-child { background:#f0f6fa }
            .meta td:first-child { width:28%; font-weight:600 }
            .next { break-before:page }
            .wide { font-size:8.5pt }
            .wide td,.wide th { padding:4px }
            .wide span { margin:0; padding:1px 3px }
            </style>
            """);
        static string Badge(string value)
        {
            string key = value.Split(' ')[0];
            string color = key is "ok" or "matched" or "failed" or "mismatched" or "attention" or "unverified" or "provisional" ? key : "";
            return $"<span class='{color}'>{H(value)}</span>";
        }
        string Join(string[] row) => string.Join(" · ", row.Select(H));
        html.Replace("A4 landscape", Paper(options) + " landscape");
        string credit = Join(new[] { "organization", "project", "author" }
            .Select(k => (string?)options?[k] ?? "").Where(v => !string.IsNullOrWhiteSpace(v)).ToArray());
        html.Append($"<title>{H(title)}</title>");
        if ((bool?)options?["cover"] == true)
            html.Append($"<div class='cover'><h1>{H(title)}</h1><h2>{credit}</h2>{Join(rows[1])}</div>");
        html.Append($"<header><h1>{H(title)}</h1><aside>{credit}</aside>");
        if (verification) html.Append($"<aside>{Join(rows[0])}</aside>");
        var summary = rows[1];
        if (verification)
            html.Append($"<b>{H(summary[0])}</b> {Badge(summary[1])} <b>{H(summary[2])}</b> {Badge(summary[3])} ");
        else
            html.Append($"<b>{H(summary[0])}</b> ");
        var counts = summary.Skip(verification ? 4 : 1).Select(s => (Label:s,
            Count:int.TryParse(s.Split('=').Last(), out int n) ? n : 0)).ToArray();
        int total = Math.Max(1, counts.Sum(x => x.Count));
        foreach (var item in counts)
            html.Append($"{Badge(item.Label)}<meter min='0' max='{total}' value='{item.Count}'></meter> ");
        html.Append($"<aside>{Join(rows[2])}</aside></header>");

        int i = 3;
        void Metadata(int end)
        {
            html.Append("<table class='meta'>");
            while (i < end)
            {
                var row = rows[i++];
                html.Append($"<tr><td>{H(row[0])}</td><td>{Join(row[1..])}</td></tr>");
            }
            html.Append("</table>");
        }
        void Grid(bool reactions = false)
        {
            var fields = rows[i++];
            int status = Array.IndexOf(fields, "Outcome");
            html.Append(fields.Length > 8 ? "<table class='wide'>" : "<table>");
            html.Append("<thead><tr>");
            foreach (var field in fields) html.Append($"<th>{H(field)}</th>");
            html.Append("</tr></thead><tbody>");
            while (i < rows.Count && rows[i].Length == fields.Length)
            {
                if (reactions && rows[i] is ["Signed extremes", _, _, _] &&
                    i + 1 < rows.Count && rows[i + 1] is ["Field", "Extreme", ..]) break;
                var row = rows[i++];
                html.Append("<tr>");
                for (int j = 0; j < row.Length; j++)
                    html.Append($"<td>{(j == status ? Badge(row[j]) : H(row[j]))}</td>");
                html.Append("</tr>");
            }
            html.Append("</tbody></table>");
        }
        if (!verification)
        {
            html.Append("<section><div><h2>Model details</h2>");
            Metadata(rows.FindIndex(i, r => r[0] == "Stage"));
            html.Append("</div>");
            if (!string.IsNullOrWhiteSpace(svg))
                html.Append($"<figure><h2>Model preview · Global XZ</h2>{svg}</figure>");
            html.Append("</section>");
            Grid();
        }
        while (i < rows.Count)
        {
            var heading = rows[i++];
            if (heading.Length == 1 || heading[0] == "Total length")
            {
                html.Append($"<aside>{Join(heading)}</aside>");
                continue;
            }
            string page = verification && i > 4 ? " class='next'" : "";
            html.Append($"<h2{page}>{Join(heading)}</h2>");
            if (verification) Metadata(rows.FindIndex(i, r => r[0] == "Check"));
            Grid(heading[0] == "Base reactions");
        }
        return html.ToString();
    }
}
