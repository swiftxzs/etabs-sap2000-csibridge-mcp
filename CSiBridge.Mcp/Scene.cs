using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace CSiBridge.Mcp;

internal static partial class StructuralTools
{
    static object MeshAudit(CsiBridgeCom c,JsonObject a)
    {
        var joints=Names(c,"PointObj").ToDictionary(id=>id,id=>Position(c,id));
        var faces=Names(c,"AreaObj").ToDictionary(id=>id,id=>Points(c,"area",id));
        return new {provenance=c.BuildProvenance(),units=c.GetPresentUnitsName(),
            mesh=Mesh(joints,faces,(double?)a["max_aspect"]??8,(double?)a["tolerance"]??1e-6)};
    }
    internal static object Mesh(Dictionary<string,double[]> joints,Dictionary<string,string[]> faces,double aspect,double tol)
    {
        if(!(aspect>=1 && tol>0))throw new ArgumentException("Check aspect and tolerance");
        var edges=new Dictionary<(string,string),int>();
        var unique=new HashSet<string>();
        List<string> issues=[];
        int count=0;
        void Flag(string s){count++;if(issues.Count<200)issues.Add(s);}
        foreach(var (id,n) in faces)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            if(n.Length<3 || n.Distinct().Count()!=n.Length){Flag(id+" invalid polygon");continue;}
            if(!unique.Add(JsonSerializer.Serialize(n.Order(StringComparer.Ordinal))))Flag(id+" duplicate face");
            List<double> lengths=[];
            double[] normal=new double[3];
            for(int i=0;i<n.Length;i++)
            {
                var x=n[i];var y=n[(i+1)%n.Length];var p=joints[x];var q=joints[y];
                var key=string.CompareOrdinal(x,y)<0?(x,y):(y,x);
                edges[key]=edges.GetValueOrDefault(key)+1;
                lengths.Add(Distance(p,q));
                for(int k=0;k<3;k++)normal[k]+=(p[(k+1)%3]-q[(k+1)%3])*(p[(k+2)%3]+q[(k+2)%3]);
            }
            double mag=Math.Sqrt(normal.Sum(x=>x*x));
            if(lengths.Min()<=tol || mag<=tol*tol)Flag(id+" degenerate");
            else if(lengths.Max()/lengths.Min()>aspect)Flag(id+" long edge ratio");
            if(mag>0 && n.Any(v=>Math.Abs(normal.Select((x,i)=>x*(joints[v][i]-joints[n[0]][i])).Sum())>tol*mag))Flag(id+" warped");
        }
        var sorted=joints.OrderBy(p=>p.Value[0]).ToArray();
        var xs=sorted.Select(p=>p.Value[0]).ToArray();
        foreach(var ((x,y),uses) in edges)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            if(uses>2)Flag(x+" / "+y+" nonmanifold");
            var p=joints[x];var q=joints[y];
            double lo=Math.Min(p[0],q[0])-tol,hi=Math.Max(p[0],q[0])+tol;
            int i=Array.BinarySearch(xs,lo);if(i<0)i=~i;else while(i>0 && xs[i-1]>=lo)i--;
            for(;i<xs.Length && xs[i]<=hi;i++)
            {
                var (id,v)=sorted[i];
                if(id==x || id==y || v[1]<Math.Min(p[1],q[1])-tol || v[1]>Math.Max(p[1],q[1])+tol ||
                    v[2]<Math.Min(p[2],q[2])-tol || v[2]>Math.Max(p[2],q[2])+tol)continue;
                if(Distance(v,p)>tol && Distance(v,q)>tol && Closest(p,q,v,v).distance<=tol)Flag($"{id} on edge {x}/{y}");
            }
        }
        return new{faces=faces.Count,free_edges=edges.Count(e=>e.Value==1),issue_count=count,issues,truncated=count>issues.Count,
            scope="Object polygons and visible joints. Free boundaries may be intentional. Internal solver mesh excluded."};
    }

    static string SceneRoot=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"csix","scenes");
    internal record Segment(string Id,string Section,double[] A,double[] B);
    internal record Snapshot(string Product,string Units,Segment[] Lines);
    static object ExportScene(CsiBridgeCom c,JsonObject a)
    {
        string units=c.GetPresentUnitsName()??throw new InvalidDataException("Missing units");
        string? kind=(string?)a["overlay"],load=(string?)a["case"];
        if(kind!=null && kind!="utilization" && string.IsNullOrWhiteSpace(load) || (double?)a["scale"]<=0)throw new ArgumentException("Specify case and positive scale");
        var ids=Names(c,"FrameObj");
        if(ids.Count is 0 or >20000)throw new ArgumentException("Expected 1..20000 frames");
        var pos=new Dictionary<string,double[]>();
        double[] P(string id)=>pos.TryGetValue(id,out var p)?p:pos[id]=Position(c,id);
        var ends=new Dictionary<string,(string,string)>();
        List<Segment> lines=[];
        foreach(var id in ids)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            var n=Points(c,"frame",id);
            ends[id]=(n[0],n[1]);
            lines.Add(new(id,(string)Call(c,"FrameObj.GetSection",id)["PropName"]!,P(n[0]),P(n[1])));
        }
        var snap=new Snapshot(c.ProductCfg.Key,units,lines.ToArray());
        var old=new Dictionary<string,Segment>();
        if(a["baseline"]!=null)
        {
            if(!Guid.TryParseExact((string?)a["baseline"],"N",out var baseline))throw new ArgumentException("Invalid snapshot ID");
            var previous=JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(Path.Combine(SceneRoot,baseline.ToString("N"),"snapshot.json")))!;
            if(previous.Units!=units || previous.Product!=snap.Product)throw new ArgumentException("Baseline units or product differ");
            old=previous.Lines.ToDictionary(l=>l.Id);
        }
        var overlay=kind==null?null:BuildOverlay(c,kind,load,(double?)a["scale"],lines.Select(l=>new Chord(l.Id,l.A,l.B)).ToArray(),ends);
        var changes=new Dictionary<string,string>();
        foreach(var l in lines)
            changes[l.Id]=a["baseline"]==null?"current":!old.Remove(l.Id,out var b)?"added":
                b.Section==l.Section && b.A.SequenceEqual(l.A) && b.B.SequenceEqual(l.B)?"unchanged":"changed";
        foreach(var id in old.Keys)changes[id]="removed";
        var delta=lines.Where(l=>changes[l.Id]!="unchanged").ToArray();
        var folder=Directory.CreateDirectory(Path.Combine(SceneRoot,Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(folder.FullName,"snapshot.json"),JsonSerializer.Serialize(snap));
        File.WriteAllText(Path.Combine(folder.FullName,"delta.json"),JsonSerializer.Serialize(new{baseline=a["baseline"],delta,removed=old.Keys}));
        var scene=new {snap.Product,units,lines=lines.Concat(old.Values),changes,overlay};
        var path=Path.Combine(folder.FullName,"viewer.html");
        File.WriteAllText(path,Viewer.Replace("__DATA__",JsonSerializer.Serialize(scene)));
        return new{path,snapshot_id=folder.Name,counts=changes.Values.GroupBy(s=>s).ToDictionary(g=>g.Key,g=>g.Count()),provenance=c.BuildProvenance(),
            scope="Frame chords by ID and assigned section. Displacements use joint extrema. Force colors use absolute station peaks."};
    }

    static object Influence(CsiBridgeCom c,JsonObject a)
    {
        if(!c.ProductCfg.IsBridge)throw new ArgumentException("Select CSiBridge");
        var pts=new List<(double X,double Y)>();
        if(a["points"] is JsonArray rows && a["table"]==null)
            foreach(var r in rows)pts.Add(((double)r!["x"]!,(double)r["y"]!));
        else if(a["points"]==null && (string?)a["table"] is string key && key.Contains("Influence",StringComparison.OrdinalIgnoreCase))
        {
            foreach(var r in BridgeDemands.DisplayRows(c,key))
            {
                if(a["filter"] is JsonObject filters && filters.Any(p=>r.GetValueOrDefault(p.Key)?.ToString()!=p.Value?.ToString()))continue;
                double Read(string field)=>WallAudit.Number(r[(string)a[field]!]!.ToString()!)??throw new ArgumentException("Non-numeric ordinate");
                pts.Add((Read("x_field"),Read("y_field")));
            }
        }
        if(pts.Count is <2 or >20000 || pts.Any(p=>!double.IsFinite(p.X+p.Y)) || pts.Zip(pts.Skip(1)).Any(p=>p.Second.X<=p.First.X))
            throw new ArgumentException("Provide one ordered influence series with strictly increasing stations");
        double min=Math.Min(0,pts.Min(p=>p.Y)),max=Math.Max(0,pts.Max(p=>p.Y));
        double Y(double y)=>310-240*(y-min)/(max==min?1:max-min);
        string points=string.Join(" ",pts.Select(p=>FormattableString.Invariant($"{65+850*(p.X-pts[0].X)/(pts[^1].X-pts[0].X):F3},{Y(p.Y):F3}")));
        string svg=FormattableString.Invariant($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 980 380' font-family='Segoe UI' fill='#15314a'><rect width='980' height='380' fill='white'/><text x='65' y='34'>{WebUtility.HtmlEncode((string?)a["label"])}</text><path d='M65 70V310H915 M65 {Y(0)}H915' stroke='#98adbd' fill='none'/><polyline points='{points}' fill='none' stroke='#007c82' stroke-width='3'/><text x='65' y='345'>{pts[0].X:G6}</text><text x='915' text-anchor='end' y='345'>{pts[^1].X:G6}</text><text x='60' text-anchor='end' y='72'>{max:G4}</text><text x='60' text-anchor='end' y='310'>{min:G4}</text></svg>");
        Directory.CreateDirectory(SceneRoot);
        string path=Path.Combine(SceneRoot,Guid.NewGuid().ToString("N")+".svg");
        File.WriteAllText(path,svg);
        var low=pts.MinBy(p=>p.Y);var high=pts.MaxBy(p=>p.Y);
        return new{path,source=(string?)a["table"]??"supplied",minimum=new{low.X,low.Y},maximum=new{high.X,high.Y},samples=pts.Count,provenance=c.BuildProvenance()};
    }
    internal const string Viewer="""
<!doctype html><meta charset=utf-8><title>csix · Frame explorer</title>
<style>body{margin:0;background:#f1f5f8;color:#132d49;font:14px system-ui}header,footer{position:fixed;left:20px;right:20px;background:white;padding:14px 20px;border:1px solid #d2dfe8;border-radius:10px;display:flex;align-items:center;gap:18px;flex-wrap:wrap}header{top:16px}footer{bottom:16px}canvas{display:block;touch-action:none}button,select{font:inherit;border:1px solid #bed1df;background:white;color:inherit;border-radius:6px;padding:6px 12px}strong{color:#007577}#info{margin-left:auto;font-weight:600}</style>
<canvas></canvas><header><b>CSIX / Frame explorer</b><strong></strong><select><option>Revision</option><option>Results</option></select><button>Reset view</button><span id=info></span></header>
<footer>Drag to orbit · Scroll to zoom · Click a member <span style="color:#078558">Added</span><span style="color:#bf6100">Changed</span><span style="color:#b43762">Removed</span><span id=legend></span></footer>
<script>
const d=__DATA__,c=document.querySelector('canvas'),g=c.getContext('2d'),s=document.querySelector('select'),o=d.overlay;
document.querySelector('strong').textContent=d.Product+' · '+d.units+' · '+d.lines.length+' members';
if(o)s.selectedIndex=1;else s.disabled=true;
let a,b,z,chosen='',segments=[],down;
const pts=d.lines.flatMap(l=>[l.A,l.B]),bounds=[0,1,2].map(i=>{const v=pts.map(p=>p[i]);return [Math.min(...v),Math.max(...v)]}),mid=bounds.map(([x,y])=>(x+y)/2),size=Math.hypot(...bounds.map(([x,y])=>y-x))||1;
function reset(){a=.65;b=.43;z=1;draw()}
function project(p){const [x,y,h]=p.map((v,i)=>v-mid[i]),t=x*Math.sin(a)+y*Math.cos(a),k=z*Math.min(innerWidth,innerHeight)*.78/size;return [innerWidth/2+k*(x*Math.cos(a)-y*Math.sin(a)),innerHeight/2-k*(h*Math.cos(b)-t*Math.sin(b)),t*Math.cos(b)+h*Math.sin(b)]}
function draw(){
 c.width=innerWidth*devicePixelRatio;c.height=innerHeight*devicePixelRatio;c.style.width=innerWidth+'px';c.style.height=innerHeight+'px';g.scale(devicePixelRatio,devicePixelRatio);
 const results=s.selectedIndex===1;
 legend.textContent=results?(o.Summary+' · blue → red by magnitude'):'';
 segments=d.lines.map(l=>{let id=l.Id,r=results&&o.DeformedChords?.[id]||l,p=project(r.A),q=project(r.B),value=results?(o.Ratios?.[id]??o.Diagrams?.[id]?.reduce((m,v)=>Math.abs(v.Value)>Math.abs(m)?v.Value:m,0)):null;return {p,q,l,value}}).sort((x,y)=>x.p[2]+x.q[2]-y.p[2]-y.q[2]);
 for(const {p,q,l,value} of segments){const id=l.Id;
 const color={added:'#078558',changed:'#bf6100',removed:'#b43762'}[d.changes[id]]||'#315677';
 g.strokeStyle=chosen===id?'#dc3600':Number.isFinite(value)?'hsl('+(210*(1-Math.abs(value)/Math.max(1e-15,Math.abs(o.MaxValue),Math.abs(o.MinValue))))+' 72% 43%)':color;
 g.lineWidth=chosen===id?5:2;g.setLineDash(d.changes[id]==='removed'?[6,5]:[]);g.beginPath();g.moveTo(...p);g.lineTo(...q);g.stroke();
 if(chosen===id)info.textContent=id+' · '+l.Section+(Number.isFinite(value)?' · '+value:'')+' · '+d.changes[id];
 }}
c.onpointerdown=e=>{down=[e.clientX,e.clientY,a,b];c.setPointerCapture(e.pointerId)};
c.onpointermove=e=>{if(down){a=down[2]+(e.clientX-down[0])*.009;b=down[3]+(e.clientY-down[1])*.009;draw()}};
c.onpointerup=e=>{if(down&&Math.hypot(e.clientX-down[0],e.clientY-down[1])<4){let best=10;chosen='';info.textContent='';
for(const {p,q,l} of segments){let x=e.clientX-p[0],y=e.clientY-p[1],u=q[0]-p[0],v=q[1]-p[1],t=Math.min(1,Math.max(0,(x*u+y*v)/(u*u+v*v||1))),r=Math.hypot(x-t*u,y-t*v);if(r<=best){best=r;chosen=l.Id}}draw()}down=null};
c.onwheel=e=>{e.preventDefault();z=Math.min(60,Math.max(.1,z*Math.exp(-e.deltaY*.001)));draw()};s.onchange=draw;window.onresize=draw;document.querySelector('button').onclick=reset;reset();
</script>
""";
}
