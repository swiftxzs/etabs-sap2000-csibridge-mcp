using System.Globalization;
using System.Text.Json.Nodes;
using static CSiBridge.Mcp.SchemaBuilder;
using Row=System.Collections.Generic.Dictionary<string,object?>;

namespace CSiBridge.Mcp;

internal static class WallAudit
{
    internal static void Register(McpServer server,CsiBridgeCom c)=>server.AddTool(new McpToolDef
    {
        Name="audit_wall_design",Toolset="inspection",ReadOnly=true,Idempotent=true,
        Description="Audit visible ETABS pier/spandrel design summaries. Native D/C, reinforcement, combos and boundary limits. Optional minimum web steel screening only.",
        InputSchema=SchemaBuilder.Object(new(){
            ["story"]=Str("Exact story"),["pier"]=Str("Exact pier"),["spandrel"]=Str("Exact spandrel"),
            ["standard"]=Str("Optional minimum distributed wall reinforcement screen",["ACI318-11","EC2-2004"]),
            ["rho_v"]=Num("Provided vertical web fraction for selected story and pier"),
            ["rho_h"]=Num("Provided horizontal web fraction for same pier"),
            ["governing_cursor"]=Int("Offset in tied maximum rows",0),["cursor"]=Int("Offset",0),["limit"]=Int("Rows 1..500",50)
        }),
        Handler=a=>c.Sta.RunAsync<object?>(()=>Read(c,a))
    });

    static string Text(Row r,string key)=>r.GetValueOrDefault(key)?.ToString()?.Trim()??"";
    internal static double? Number(string text)
    {
        string value=text.Trim().TrimEnd('%').Trim().Replace(',','.');
        return double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) && double.IsFinite(n)?n:null;
    }

    internal static object? Screen(JsonObject a)
    {
        string? standard=(string?)a["standard"];
        if(standard==null && a["rho_v"]==null && a["rho_h"]==null) return null;
        if(standard is not ("ACI318-11" or "EC2-2004") || string.IsNullOrWhiteSpace((string?)a["pier"]) ||
            string.IsNullOrWhiteSpace((string?)a["story"]) || (double?)a["rho_v"] is not double v ||
            (double?)a["rho_h"] is not double h || !(v>=0 && v<1 && h>=0 && h<1))
            throw new ArgumentException("Screening requires standard, story, pier and provided web fractions rho_v and rho_h in [0,1)");
        bool aci=standard=="ACI318-11";
        double minV=aci ? .0025 : .002, minH=aci ? .0025 : Math.Max(.001,.25*v);
        return new {standard,source="User-supplied distributed web fractions",rho_v=v,rho_h=h,
            min_vertical=minV,min_horizontal=minH,below_vertical=v<minV,below_horizontal=h<minH,
            basis=aci?"ACI 318-11 21.9.2.1 special walls, no low-shear reduction":
                "EN 1992-1-1:2004 9.6.2-3 recommended minima, check National Annex",
            scope="Minimum ratios only. Verify applicability, face distribution, spacing, detailing and seismic provisions separately."};
    }

    internal static Row Inspect(string table,int index,Row r)
    {
        double? N(string key)=>Number(Text(r,key));
        List<string> issues=[];
        List<string> gaps=[];
        var dc=N("DCRatio");
        if(dc>1) issues.Add("D/C exceeds 1");
        if(N("CurrPcent")<N("ReinfPcent")) issues.Add("Current reinforcement below required percentage");
        foreach(var key in new[]{"WarnMsg","ErrMsg"})
            if(Text(r,key) is not ("" or "None" or "No Message")) issues.Add(Text(r,key));
        var boundary=new List<object>();
        foreach(var (field,limit) in new[]{("StrCompLft","StrLimitLft"),("StrCompRt","StrLimitRt"),
            ("CDepthLeft","CLimitLeft"),("CDepthRight","CLimitRight"),("NCompStr","NCompStrLim"),("IRotDemand","IRotCap")})
        {
            if(Text(r,field)=="" && Text(r,limit)=="") continue;
            double? demand=N(field), capacity=N(limit);
            bool? exceeds=demand!=null && capacity>0 ? demand>capacity : null;
            boundary.Add(new{field,limit,demand,capacity,exceeds});
            if(exceeds==true) issues.Add($"{field} exceeds {limit}");
            if(exceeds==null) gaps.Add($"Incomplete {field}/{limit}");
        }
        var combos=r.Where(p=>p.Key.EndsWith("Cmb",StringComparison.OrdinalIgnoreCase) ||
            p.Key.Contains("Combo",StringComparison.OrdinalIgnoreCase)).Where(p=>Text(r,p.Key)!="").ToDictionary();
        string[] metrics=["DCRatio","ReinfPcent","CurrPcent","TopRebarRat","BotRebarRat","ShearAv","BZoneL","BZoneR","BZoneLength"];
        foreach(string key in metrics)
            if(Text(r,key)!="" && N(key)==null) gaps.Add("Unreadable "+key);
        if(!metrics.Any(k=>N(k)!=null)) gaps.Add("No recognized numerical design metrics");
        if(combos.Count==0) gaps.Add("No governing combinations reported");
        if(Text(r,"Pier")!="" && boundary.Count==0) gaps.Add("No boundary limit pairs reported");
        return new() {["table"]=table,["source_row"]=index,["story"]=Text(r,"Story"),["pier"]=Text(r,"Pier"),
            ["spandrel"]=Text(r,"Spandrel"),["station"]=Text(r,"Station"),["dc_ratio"]=dc,
            ["metrics"]=metrics.ToDictionary(k=>k,N),["governing_combinations"]=combos,["boundary_checks"]=boundary,
            ["issues"]=issues,["evidence_gaps"]=gaps,["native"]=r};
    }

    static object Read(CsiBridgeCom c,JsonObject a)
    {
        if(!c.ProductCfg.IsEtabs) throw new ArgumentException("Select ETABS first");
        int offset=(int?)a["cursor"]??0,limit=(int?)a["limit"]??50;
        int tieOffset=(int?)a["governing_cursor"]??0;
        if(tieOffset<0 || offset<0 || limit is <1 or >500 || a["pier"]!=null && a["spandrel"]!=null)
            throw new ArgumentException("Choose one element type and a valid page");
        var screen=Screen(a);
        bool current=c.IsModelLocked() && (c.AnalyzedRevision==null || c.AnalyzedRevision==c.ModelRevision);
        string freshness=!current?"stale_or_unlocked":c.AnalyzedRevision==null?"analysis_revision_unknown":"analysis_revision_matches";
        int total=0,findings=0,gaps=0,ties=0;
        double? max=null;
        List<Row> rows=[],governing=[];
        List<string> unavailable=[];
        if(current)
        {
            var inv=c.Checked("DatabaseTables.GetAvailableTables").Outputs;
            foreach(var key in CsiBridgeCom.RowsFromColumns(inv,CsiBridgeCom.CountKey(inv)).Select(r=>Text(r,"TableKey"))
                .Where(k=>k.Contains("Pier Design Summary",StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Spandrel Design Summary",StringComparison.OrdinalIgnoreCase)).Distinct().Order(StringComparer.Ordinal))
            {
                StaExecutor.Token.ThrowIfCancellationRequested();
                try
                {
                    int i=0;
                    foreach(var r in BridgeDemands.DisplayRows(c,key))
                    {
                        i++;
                        if(new[]{"Story","Pier","Spandrel"}.Any(k=>a[k.ToLowerInvariant()] is JsonNode filter && Text(r,k)!=(string?)filter)) continue;
                        StaExecutor.Token.ThrowIfCancellationRequested();
                        var detail=Inspect(key,i,r);
                        if(total++>=offset && rows.Count<limit) rows.Add(detail);
                        if(((List<string>)detail["issues"]!).Count>0) findings++;
                        if(((List<string>)detail["evidence_gaps"]!).Count>0) gaps++;
                        if(detail["dc_ratio"] is double dc)
                        {
                            if(max==null || dc>max) { max=dc; ties=0; governing.Clear(); }
                            if(dc==max && ties++>=tieOffset && governing.Count<limit) governing.Add(detail);
                        }
                    }
                }
                catch(CsiError e){unavailable.Add(key+" - "+e.Message);}
            }
        }
        return new {available=total>0,reason=!current?"Requires locked, current analysis":total==0?"No matching visible design summaries":null,
            freshness,design_freshness="unknown",warning=freshness=="analysis_revision_unknown"?"Analysis revision unknown. Verify design after reopening.":null,
            units=c.GetPresentUnitsName(),provenance=c.BuildProvenance(),unavailable,total,findings,rows_with_gaps=gaps,max_dc_ratio=max,
            governing,governing_total=ties,governing_next_cursor=tieOffset+governing.Count<ties?(int?)(tieOffset+governing.Count):null,
            screening=total>0?screen:null,rows,next_cursor=offset+rows.Count<total?(int?)(offset+rows.Count):null,
            scope="Visible summaries. Confirm current wall design independently. Missing evidence is unknown."};
    }
}
