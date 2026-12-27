using System.Globalization;
using Row = System.Collections.Generic.Dictionary<string,object?>;

namespace CSiBridge.Mcp;

internal static class SteelBatches
{
    internal static bool IsDependency(BridgeBatches.Demand d) =>
        d.Set.Equals("Mdnc Combo",StringComparison.OrdinalIgnoreCase) || d.Set.Equals("Mdc Combo",StringComparison.OrdinalIgnoreCase);

    internal static string? Family(Dictionary<string,string> types) => types.Count==2
        ? new[]{"StIComp","StUComp"}.SingleOrDefault(f=>types.Values.ToHashSet().SetEquals([f+"Strength",f+"Service"])) : null;

    internal static Dictionary<string,string> Tables(Dictionary<string,string> types)
    {
        var family=Family(types)??throw new InvalidDataException("Expected steel service and strength requests");
        var names=new Dictionary<string,string>();
        foreach(var (request,type) in types)
        {
            bool strength=type.EndsWith("Strength",StringComparison.Ordinal);
            string prefix=(family=="StIComp"?"SteelIComp":"SteelUComp")+(strength?"Strgth-":"Serv-");
            List<string> parts=["Prop","FlxPs","FlxNg"];
            if(strength) parts.AddRange(["Shear","ShrCnectr"]);
            if(strength && family=="StIComp") parts.AddRange(["FractrPos","FractrNeg"]);
            foreach(var part in parts) names.Add(prefix+part,request);
        }
        return names;
    }

    internal static bool HasRatio(string key)=>!key.EndsWith("-Prop",StringComparison.Ordinal) &&
        !key.EndsWith("-ShrCnectr",StringComparison.Ordinal);

    internal static void Validate(string bridge,Dictionary<string,string> types,
        Dictionary<string,HashSet<BridgeBatches.Cut>> scope,Dictionary<string,List<Row>> tables)
    {
        var expected=Tables(types);
        if(tables.Count!=expected.Count+1 || !tables.ContainsKey("status")) throw new InvalidDataException("Incomplete steel tables");
        var girders=new Dictionary<string,HashSet<(string,string,string)>>();
        foreach(var (suffix,request) in expected)
        {
            var key=tables.Keys.Single(k=>k.EndsWith(" - "+suffix,StringComparison.Ordinal));
            var locations=new HashSet<(string,string,string)>();
            var cuts=new HashSet<BridgeBatches.Cut>();
            foreach(var r in tables[key])
            {
                string F(string n)=>r.GetValueOrDefault(n)?.ToString()?.Trim()??"";
                string station=F("Station"),side=F("Location"),girder=F("Girder");
                if(F("BridgeObj")!=bridge || F("Request")!=request || girder=="" || !locations.Add((station,side,girder)))
                    throw new InvalidDataException($"Missing or duplicate steel location in {key}");
                cuts.Add(new(station,side));
                string field=HasRatio(key)?"DCRatio":suffix.EndsWith("-Prop",StringComparison.Ordinal)?"GirderDist":"PNom";
                if(!double.TryParse(F(field).Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out var value) ||
                    !double.IsFinite(value) || HasRatio(key) && (F("DSet")=="" || F("Combo")==""))
                    throw new InvalidDataException($"Missing steel result {field} at {station} {side} {girder} in {key}");
            }
            if(!cuts.SetEquals(scope[request]) || girders.TryGetValue(request,out var other) && !other.SetEquals(locations))
                throw new InvalidDataException("Steel coverage mismatch "+key);
            girders[request]=locations;
        }
    }
}
