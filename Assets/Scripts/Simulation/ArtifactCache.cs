using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    internal sealed class ArtifactCache
    {
        internal const int Rules = 4;
        readonly string directory;
        static bool warned;
        internal static int Hits, Builds, CompiledHits;
        public ArtifactCache(string directory) => this.directory=directory;

        static JToken Sort(JToken t)
        {
            if (t is JObject o) return new JObject(o.Properties().OrderBy(x=>x.Name,StringComparer.Ordinal).Select(x=>new JProperty(x.Name,Sort(x.Value))));
            if (t is JArray a) return new JArray(a.Select(Sort));
            return t;
        }

        internal static string Hash(object value)
        {
            var token=value as JToken ?? JToken.FromObject(value);
            using var sha=SHA256.Create();
            var bytes=Encoding.UTF8.GetBytes(Sort(token).ToString(Formatting.None));
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }

        static object Dependencies(ChipDescription d,Definition[] children) =>
            d.SubChips.Select((child,i)=>new { instanceID=child.ID, name=child.Name, childGraphHash=children[i].Hash }).ToArray();

        internal static string Graph(ChipDescription d, Definition[] children, out string source)
        {
            source=Hash(JObject.Parse(Serializer.SerializeChipDescription(d)));
            return Hash(new object[]{source,Dependencies(d,children)});
        }

        static JObject Header(string kind,Definition def,string source)
        {
            var d=def.Source;
            int schema=kind=="LUT"?2:3;
            int compiler=kind=="LUT"?3:5;
            string options=kind=="LUT" ? Hash(new { bits=16, rules=Rules }) :
                Hash(new { tree64=2, pack=Simulator.Pack, profile=Simulator.Pack ? Platform : "off" });
            var ports=d.InputPins.Concat(d.OutputPins).Select((p,i)=>new { id=p.ID, input=i<d.InputPins.Length, width=(int)p.BitCount }).ToArray();
            return JObject.FromObject(new
            {
                kind,schemaVersion=schema,compilerVersion=compiler,semanticsVersion=Rules,chipName=d.Name,
                sourceHash=source,dependencies=Dependencies(d,def.Children),graphHash=def.Hash,optionsHash=options,
                artifactKey=Hash(new object[]{kind,schema,compiler,Rules,def.Hash,options}),ports
            });
        }

        string PathFor(JObject header)
        {
            string name=(string)header["chipName"];
            if (directory==null || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0) return null;
            return Path.Combine(directory,(string)header["kind"],name+".json");
        }

        JObject Read(JObject header)
        {
            string path=PathFor(header);
            if (path==null) return null;
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length>32*1024*1024) return null;
                using var reader=new JsonTextReader(File.OpenText(path)) { MaxDepth=48, DateParseHandling=DateParseHandling.None, CloseInput=true };
                var doc=JObject.Load(reader);
                if (reader.Read()) return null;
                string checksum=(string)doc["payloadHash"];
                doc.Remove("payloadHash");
                if (Hash(doc)!=checksum) return null;
                foreach(var prop in header.Properties())
                    if(!JToken.DeepEquals(prop.Value,doc[prop.Name])) return null;
                return doc["payload"] as JObject;
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidCastException or FormatException or OverflowException) { return null; }
        }

        void Write(JObject doc,object data)
        {
            string path=PathFor(doc);
            if (path==null) return;
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                doc["payload"]=JObject.FromObject(data);
                doc["payloadHash"]=Hash(doc);
                File.WriteAllText(tmp,doc.ToString(Formatting.Indented),new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp,path,null);
                else File.Move(tmp,path);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (!warned) { warned=true; Simulator.CacheWarning=e.Message; }
            }
            finally { try { if(File.Exists(tmp)) File.Delete(tmp); } catch(IOException) {} catch(UnauthorizedAccessException) {} }
        }

        internal TruthTable ReadTable(Definition def,string source)
        {
            try
            {
                var t=Read(Header("LUT",def,source))?.ToObject<TruthTable>();
                if(t==null || t.inputBits!=def.Source.InputPins.Sum(p=>(int)p.BitCount) ||
                    t.outputBits!=def.Source.OutputPins.Sum(p=>(int)p.BitCount) || t.rowCount!=1<<t.inputBits ||
                    t.values==null || t.values.Length!=(checked(t.rowCount*t.outputBits)+7)/8 ||
                    t.zMasks!=null && t.zMasks.Length!=t.values.Length || t.encoding!="lsb0" || t.fallbackRef!=def.Hash ||
                    t.zPolicy!=(def.BinarySafe ? "data" : "fallback") ||
                    t.directOp is not (null or "NOT" or "AND" or "OR" or "XOR" or "NAND" or "NOR" or "XNOR") ||
                    t.delayTicks!=(t.directOp!=null ? 1 : def.Delay) ||
                    t.historyTicks!=(t.directOp!=null ? 1 : def.History) ||
                    !(t.outputDelays??Array.Empty<int>()).SequenceEqual(def.OutputDelays??Array.Empty<int>()) ||
                    t.snapshotStrategy!=(t.directOp!=null ? "basic" : def.Delay>0 ? "timed" : "flat") ||
                    t.delayTicks>1 && (t.startupEvents?.Length!=t.delayTicks-1 || t.startupEvents.Any(x=>x?.Length!=def.Source.OutputPins.Length))) return null;
                Hits++;
                return t;
            }
            catch(Exception e) when(e is JsonException or FormatException or OverflowException or ArgumentException) { return null; }
        }

        internal void WriteTable(Definition def,string source)
        {
            Builds++;
            Write(Header("LUT",def,source),def.Table);
        }

        static readonly string Platform=Hash(new
        {
            kernel=2, runtime=Environment.Version.ToString(), os=Environment.OSVersion.ToString(),
            cpu=Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), cores=Environment.ProcessorCount, pointer=IntPtr.Size
        });

        // A profile is only useful for the exact source-derived program. Never
        // dispatch an index or lane mapping received solely from JSON.
        internal bool RestoreProfile(Definition def,Instruction[] candidate,int slots,out long[] times)
        {
            times=null;
            if(directory==null) return false;
            var data=Read(Header("Compiled",def,def.SourceHash));
            if(data?["timingProfile"] is not JObject profile ||
                profile["times"] is not JArray samples || samples.Count!=16 ||
                !JToken.DeepEquals(profile["key"],ProfileKey(slots)) ||
                !JToken.DeepEquals(data["laneRoutes"],JArray.FromObject(candidate)) ||
                !JToken.DeepEquals(data["packedGroups"],Groups(candidate))) return false;
            times=new long[16];
            for(int i=0;i<times.Length;i++)
            {
                if(samples[i].Type!=JTokenType.Integer || !long.TryParse(samples[i].ToString(),out times[i]) || times[i]<=0) return false;
            }
            return true;
        }

        static JObject ProfileKey(int slots) => JObject.FromObject(new
        {
            platform=Platform, slots, Simulator.Burst, LogicBlock.Simplify, LogicBlock.Fold, LogicBlock.Cse,
            rates=new[]{1,10,50,100}, frequency=System.Diagnostics.Stopwatch.Frequency
        });

        static JArray Groups(Instruction[] code) => JArray.FromObject(code.Select((op,i)=>(op,i))
            .Where(pair=>pair.op.Kind==Logic.Packed).Select(pair=>new
            {
                offset=pair.i, word=pair.op.A, lanes=pair.op.B, operation=(int)code[pair.i+1].Kind,
                validLanes=(ulong.MaxValue>>(64-pair.op.B)).ToString("x16")
            }).ToArray());

        internal void Link(Definition def,string source,Instruction[] candidate=null,int slots=0,long[] times=null)
        {
            if(directory==null) return;
            var header=Header("Compiled",def,source);
            var d=def.Source;
            var instructions=def.Children.Select((c,i)=>new { op=(int)c.Source.ChipType, instanceID=d.SubChips[i].ID, rank=i }).ToArray();
            var routes=def.Routes;
            var ranges=routes.ToLookup(r=>r[0],r=>r[1]);
            var targetOffsets=new int[def.Ports.Length+1];
            var targets=new int[routes.Length];
            int cursor=0;
            for(int i=0;i<def.Ports.Length;i++)
            {
                foreach(int j in ranges[i]) targets[cursor++]=j;
                targetOffsets[i+1]=cursor;
            }
            var driven=new bool[def.Ports.Length];
            foreach(var pair in routes) driven[pair[1]]=true;
            var constants=Enumerable.Range(0,driven.Length).Where(i=>!driven[i] && def.Ports[i][3]==0).ToArray();
            var layout=new Tree64Layout(instructions.Length);
            var payload=JObject.FromObject(new
            {
                variants=new[]{new {model=0, strategy=def.Pure?"dag":"compatibility"},new {model=1,strategy=def.Table?.snapshotStrategy??"flat"}},
                instructions,routes,levels=def.Levels,regions=def.Order,scc=def.Components,tree64Layout=layout,
                targetOffsets,targets,constants,operands=def.Ports,signalCount=def.Ports.Length,
                childRefs=def.Children.Select(c=>c.Hash).ToArray(),lutRefs=def.Table==null?Array.Empty<string>():new[]{Hash(def.Table)},
                stateLayout=def.Children.Select(c=>c.Source.OutputPins.Length).ToArray(),pinMap=header["ports"],
                packedGroups=Array.Empty<int>(),laneRoutes=Array.Empty<int>()
            });
            if(candidate!=null)
            {
                payload["packedGroups"]=Groups(candidate);
                payload["laneRoutes"]=JArray.FromObject(candidate);
                payload["timingProfile"]=JObject.FromObject(new { key=ProfileKey(slots), times });
                Write(header,payload);
                return;
            }
            var existing=Read(header);
            if(Simulator.Pack && existing?.Remove("timingProfile")==true)
            {
                // Optional profile data is validated when binding a native block.
                existing["packedGroups"]=new JArray();
                existing["laneRoutes"]=new JArray();
            }
            if (JToken.DeepEquals(existing,payload))
            {
                // Use only source-validated indices in the instance binder.
                def.Routes=existing["routes"].ToObject<int[][]>();
                def.Order=existing["regions"].ToObject<int[]>();
                CompiledHits++;
            }
            else Write(header,payload);
        }
    }
}
