using System.Text.Json.Nodes;
using System.Globalization;

namespace CSiBridge.Mcp;

internal static partial class StructuralTools
{
    internal record Grid(List<Member> Members,List<double[][]> Floors,int Joints);
    internal static Grid BuildingGrid(int nx,int ny,int nz,double dx,double dy,double dz,bool floors)
    {
        if (nx is <1 or >100 || ny is <1 or >100 || nz is <1 or >100 ||
            new[]{dx,dy,dz}.Any(v=>v<=0 || !double.IsFinite(v*100)) ||
            (nx+1)*(ny+1)*nz>1000)
            throw new ArgumentException("Use 1..100 bays/stories, positive finite spacing and at most 1000 elevated grid points");
        double[] P(int i,int j,int k)=>[i*dx,j*dy,k*dz];
        Grid g=new([],[],(nx+1)*(ny+1)*(nz+1));
        for(int k=1;k<=nz;k++)
        for(int j=0;j<=ny;j++)
        for(int i=0;i<=nx;i++)
        {
            var p=P(i,j,k);
            g.Members.Add(new(P(i,j,k-1),p));
            if(i<nx) g.Members.Add(new(p,P(i+1,j,k)));
            if(j<ny) g.Members.Add(new(p,P(i,j+1,k)));
            if(floors && i<nx && j<ny) g.Floors.Add([p,P(i+1,j,k),P(i+1,j+1,k),P(i,j+1,k)]);
        }
        return g;
    }

    static object FrameDefinition(CsiBridgeCom c,string section)=>new {
        properties=Call(c,"PropFrame.GetSectProps",section),material=Call(c,"PropFrame.GetMaterial",section),
        modifiers=Call(c,"PropFrame.GetModifiers",section)};

    static object Building(CsiBridgeCom c,JsonObject a,bool preview)
    {
        int nx=(int)a["bays"]!, ny=(int?)a["bays_y"]??0,nz=(int?)a["stories"]??0;
        double dz=(double)a["height"]!, dx=(double)a["width"]!,dy=(double?)a["depth"]??0;
        string section=(string)a["section"]!, support=(string?)a["base"]??"free";
        string? slab=(string?)a["slab"],pattern=(string?)a["pattern"];
        double? gravity=(double?)a["gravity"];
        var grid=BuildingGrid(nx,ny,nz,dx,dy,dz,slab!=null);
        double[] Axis(string key,int count,double step)
        {
            var lengths=a[key]?.AsArray().Select(v=>(double)v!).ToArray()??Enumerable.Repeat(step,count).ToArray();
            if(lengths.Length!=count || lengths.Any(v=>!double.IsFinite(v*100) || v<=0)) throw new ArgumentException("Invalid "+key);
            var axis=new double[count+1];
            for(int i=0;i<count;i++)axis[i+1]=axis[i]+lengths[i];
            return axis;
        }
        var x=Axis("x_widths",nx,dx);var y=Axis("y_widths",ny,dy);var z=Axis("story_heights",nz,dz);
        double[] Map(double[] p)=>[x[(int)Math.Round(p[0]/dx)],y[(int)Math.Round(p[1]/dy)],z[(int)Math.Round(p[2]/dz)]];
        string beam=(string?)a["beam_section"]??section;
        string? wall=(string?)a["wall"],mat=(string?)a["foundation"];
        var walls=new List<double[][]>();var mats=new List<double[][]>();
        grid=grid with {Members=grid.Members.Select(m=>new Member(Map(m.Start),Map(m.End))).ToList(),
            Floors=grid.Floors.Select(f=>f.Select(Map).ToArray()).ToList()};
        var holes=new HashSet<(int,int,int)>();
        foreach(var hole in a["openings"]?.AsArray()??[])
        {
            int i=(int)hole!["i"]!,j=(int)hole["j"]!,k=(int)hole["story"]!;
            if(slab==null || i<0 || i>=nx || j<0 || j>=ny || k<1 || k>nz || !holes.Add((i,j,k)))
                throw new ArgumentException("Invalid or duplicate opening");
            grid.Floors.RemoveAll(f=>f[0].SequenceEqual(new[]{x[i],y[j],z[k]}));
        }
        if(gravity!=null && grid.Floors.Count==0)throw new ArgumentException("Gravity requires remaining panels");
        if(mat!=null)for(int i=0;i<nx;i++)for(int j=0;j<ny;j++)
            mats.Add([[x[i],y[j],0],[x[i+1],y[j],0],[x[i+1],y[j+1],0],[x[i],y[j+1],0]]);
        var selected=new HashSet<(int,int,string)>();
        foreach(var bay in a["wall_bays"]?.AsArray()??[])
        {
            int i=(int)bay!["i"]!,j=(int)bay["j"]!;string axis=(string)bay["axis"]!;
            int u=i+(axis=="X"?1:0),v=j+(axis=="Y"?1:0);
            if(wall==null || i<0 || j<0 || u>nx || v>ny || axis is not ("X" or "Y") || !selected.Add((i,j,axis)))
                throw new ArgumentException("Invalid or duplicate wall bay");
            for(int k=1;k<=nz;k++)walls.Add([[x[i],y[j],z[k-1]],[x[u],y[v],z[k-1]],[x[u],y[v],z[k]],[x[i],y[j],z[k]]]);
        }
        if(wall!=null && walls.Count==0)throw new ArgumentException("Specify wall_bays");
        var frameNames=Names(c,"PropFrame");
        var areaNames=Names(c,"PropArea");
        var areaProps=new[]{slab,wall,mat}.OfType<string>().Distinct().ToArray();
        if(!frameNames.Contains(beam)||areaProps.Any(p=>!areaNames.Contains(p)))throw new ArgumentException("Missing beam or area property");
        var properties=new {
            frames=new[]{section,beam}.Distinct().ToDictionary(f=>f,f=>FrameDefinition(c,f)),
            areas=areaProps.ToDictionary(p=>p,p=>Call(c,!c.ProductCfg.IsEtabs?"PropArea.GetShell_1":p==wall?"PropArea.GetWall":"PropArea.GetSlab",p)),
            load=pattern==null?null:Call(c,"LoadPatterns.GetSelfWTMultiplier",pattern)
        };
        if(support is not ("free" or "fixed" or "pinned") || gravity.HasValue!=(pattern!=null) ||
            gravity is double q && (slab==null || !double.IsFinite(q) || q<=0 || !Names(c,"LoadPatterns").Contains(pattern!)))
            throw new ArgumentException("Use free, pinned or fixed bases. Gravity requires a slab, positive pressure and existing pattern");
        if(string.IsNullOrWhiteSpace(section) || slab!=null && string.IsNullOrWhiteSpace(slab) ||
            c.IsModelLocked() || new[]{"PointObj","FrameObj","AreaObj"}.Any(t=>Names(c,t).Count!=0) ||
            !frameNames.Contains(section))
            throw new ArgumentException("Requires an unlocked empty model and existing section and area properties");
        bool Near(double x,double y)=>Math.Abs(x-y)<=1e-8*Math.Max(1,Math.Abs(y));
        if(c.ProductCfg.IsEtabs)
        {
            var s=c.Checked("Story.GetStories_2").Outputs;
            if(!Near(Coordinate(s["BaseElevation"]),0) || s["StoryElevations"] is not List<object?> heights ||
                heights.Count!=nz || heights.Where((v,i)=>!Near(Coordinate(v),z[i+1])).Any())
                throw new ArgumentException("ETABS requires an empty grid with base 0 and matching story elevations");

        }
        var plan=new {x,y,z,beam,wall,mat,properties,wall_bays=selected.Select(b=>new{i=b.Item1,j=b.Item2,axis=b.Item3}),openings=a["openings"],product=c.ProductCfg.Key,model=c.ModelFile(),session=c.ModelSession,revision=c.ModelRevision,
            units=c.GetPresentUnitsName()??throw new InvalidDataException("Missing units"),section,support,slab,gravity,pattern,
            direction="Global -Z, pressure in current force/length squared",nx,ny,nz,dx,dy,dz,
            joints=grid.Joints,frames=grid.Members.Count,panels=grid.Floors.Count,wall_count=walls.Count,foundation_count=mats.Count,
            layout="Columns at all intersections, beams along both axes, optional floor panels except openings. Origin (0,0,0)."};
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(plan)));
        if(preview) return new {plan,approved_plan=digest};
        if((string?)a["approved_plan"]!=digest) throw new ArgumentException("Preview current plan and confirm its digest");
        List<string> frames=[],slabs=[],wallIds=[],matIds=[];
        var nodes=new Dictionary<(double X,double Y,double Z),string>();
        void Verify(string id,double[] p)
        {
            var key=(p[0],p[1],p[2]);
            if(nodes.TryGetValue(key,out var old) ? old!=id : !Position(c,id).Zip(p,Near).All(x=>x))
                throw new InvalidDataException($"Incorrect joint or connectivity {id}");
            nodes[key]=id;
        }
        var assigned=new Dictionary<string,(Member Member,string Section)>();
        foreach(var m in grid.Members)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            var p=m.Start; var b=m.End;
            string chosen=p[2]==b[2]?beam:section;
            var id=(string)c.Checked("FrameObj.AddByCoord",new object[]{p[0],p[1],p[2],b[0],b[1],b[2],"",chosen}).Outputs["Name"]!;
            frames.Add(id);
            assigned.Add(id,(m,chosen));
        }
        if(c.ProductCfg.IsEtabs)
        {
            var all=c.Checked("FrameObj.GetAllFrames").Outputs;
            var rows=CsiBridgeCom.RowsFromColumns(all,"NumberNames");
            if(rows.Count!=assigned.Count)throw new InvalidDataException("Bulk frame count mismatch");
            foreach(var r in rows)
            {
                var pair=assigned[(string)r["MyName"]!];
                void End(int n,double[] pt)
                {
                    string id=(string)r["PointName"+n]!;
                    if(!new[]{"X","Y","Z"}.Select(axis=>Coordinate(r["Point"+n+axis])).Zip(pt,Near).All(ok=>ok))
                        throw new InvalidDataException("Bulk coordinates differ");
                    var key=(pt[0],pt[1],pt[2]);
                    if(nodes.TryGetValue(key,out var other) && other!=id)throw new InvalidDataException("Disconnected frame");
                    nodes[key]=id;
                }
                End(1,pair.Member.Start);End(2,pair.Member.End);
                if((string?)r["PropName"]!=pair.Section)throw new InvalidDataException("Wrong frame section");
            }
        }
        else foreach(var (id,pair) in assigned)
        {
            var ends=Points(c,"frame",id);
            Verify(ends[0],pair.Member.Start); Verify(ends[1],pair.Member.End);
            if((string?)Call(c,"FrameObj.GetSection",id)["PropName"]!=pair.Section)throw new InvalidDataException("Wrong section "+id);
        }
        foreach(var (_,id) in nodes.Where(n=>n.Key.Z==0))
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            bool fix=support=="fixed",hold=support!="free";
            bool[] restraints=[hold,hold,hold,fix,fix,fix];
            if(hold) c.Checked("PointObj.SetRestraint",new object[]{id,restraints});
            if(!((List<object?>)Call(c,"PointObj.GetRestraint",id)["Value"]!).Cast<bool>().SequenceEqual(restraints))
                throw new InvalidDataException("Wrong base restraint "+id);
        }
        foreach(var (panels,property,ids) in new[]{(grid.Floors,slab,slabs),(walls,wall,wallIds),(mats,mat,matIds)})
        foreach(var corners in panels)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            var joints=corners.Select(p=>nodes[(p[0],p[1],p[2])]).ToArray();
            string id=(string)c.Checked("AreaObj.AddByPoint",new object[]{4,joints,"",property!}).Outputs["Name"]!;
            ids.Add(id);
            if(!Points(c,"area",id).SequenceEqual(joints) || (string?)Call(c,"AreaObj.GetProperty",id)["PropName"]!=property)
                throw new InvalidDataException("Wrong panel "+id);
            if(ids==slabs && gravity is double load)
            {
                c.Checked("AreaObj.SetLoadUniform",new object[]{id,pattern!,-load,6,true,"Global"});
                var row=CsiBridgeCom.RowsFromColumns(Call(c,"AreaObj.GetLoadUniform",id),"NumberItems").Single();
                // ETABS canonicalizes negative global Z to positive gravity.
                int direction=Convert.ToInt32(row["Dir"],CultureInfo.InvariantCulture);
                if((string?)row["LoadPat"]!=pattern || direction is not (6 or 10) ||
                    !Near(Coordinate(row["Value"]),direction==10 ? load : -load) || !string.Equals((string?)row["CSys"],"Global",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Wrong pressure "+id);
            }
        }
        if(Names(c,"PointObj").Count!=grid.Joints || Names(c,"FrameObj").Count!=frames.Count || Names(c,"AreaObj").Count!=slabs.Count+wallIds.Count+matIds.Count)
            throw new InvalidDataException("Unexpected building inventory. Inspect partial model.");
        return new {plan,frames,slabs,walls=wallIds,foundations=matIds,warning="Prototype only. Review stability, load paths, self-weight and mesh before analysis."};
    }
}
