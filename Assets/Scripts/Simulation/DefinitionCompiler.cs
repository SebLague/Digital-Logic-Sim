using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Immutable per-definition link data. Slot numbers are local to the definition.
    internal sealed class Definition
    {
        internal string Hash;
        internal bool Pure, Route, BinarySafe, Cyclic;
        internal int[] Order, Levels, Components;
        internal Dictionary<(bool,bool,bool,bool),bool> Profiles;
        internal int[][] Ports, Routes;
        internal TruthTable Table;
        internal int Delay;
        internal int[] OutputDelays;
        internal ArtifactCache Storage;
        internal string SourceHash;
        internal int History;
        internal ChipDescription Source;
        internal Definition[] Children;
        List<uint[]> images;
        internal uint[] Rom(uint[] data)
        {
            if(data==null || data.Length!=256) throw new InvalidDataException("Expected a 256-word ROM");
            images ??= new List<uint[]>();
            foreach(var image in images) if(image.AsSpan().SequenceEqual(data)) return image;
            var copy=(uint[])data.Clone();
            images.Add(copy);
            return copy;
        }
    }

    [Serializable]
    internal sealed class TruthTable
    {
        public int inputBits, outputBits, rowCount, delayTicks, historyTicks;
        public string encoding = "lsb0", directOp, snapshotStrategy, zPolicy, fallbackRef, replayRef;
        public byte[] values, zMasks;
        public uint[][] startupEvents;
        public int[] outputDelays;

        internal static int Width(SimPin[] pins)
        {
            int n = 0;
            foreach (var p in pins) n = checked(n+p.Width);
            return n;
        }

        internal static TruthTable Create(SimChip chip, Definition definition)
        {
            int n = Width(chip.InputPins), m = Width(chip.OutputPins);
            if (n>16 || m==0 || (long)m*(1<<n) > 64*1024*1024) return null;
            int bytes = (m*(1<<n)+7)/8;
            var t = new TruthTable
            {
                inputBits=n, outputBits=m, rowCount=1<<n, values=new byte[bytes], zMasks=new byte[bytes],
                zPolicy=definition.BinarySafe ? "data" : "fallback", fallbackRef=definition.Hash, replayRef=definition.Hash
            };
            var program = new PureProgram(chip);
            for (int row=0;row<t.rowCount;row++)
            {
                int index = row;
                foreach (var p in chip.InputPins)
                {
                    p.State = (uint)(index & ((1<<p.Width)-1));
                    index >>= p.Width;
                }
                program.Run();
                int bit = row*m;
                foreach (var p in chip.OutputPins)
                {
                    uint mask = (1u<<p.Width)-1;
                    // A full disconnected state is significant even outside the logical width.
                    if ((p.State & ~(mask | (mask<<16)))!=0) return null;
                    for (int b=0;b<p.Width;b++,bit++)
                    {
                        t.values[bit>>3] |= (byte)(((p.State>>b)&1)<<(bit&7));
                        t.zMasks[bit>>3] |= (byte)(((p.State>>(16+b))&1)<<(bit&7));
                    }
                }
            }
            if (!t.zMasks.Any(v=>v!=0)) t.zMasks = null;
            t.directOp = t.Recognize(chip);
            t.snapshotStrategy = t.directOp != null ? "basic" : definition.Delay>0 ? "timed" : "flat";
            t.delayTicks = t.directOp != null ? 1 : definition.Delay;
            if(t.directOp==null) t.outputDelays=definition.OutputDelays;
            t.historyTicks = t.directOp != null ? 1 : definition.History;
            return t;
        }

        string Recognize(SimChip chip)
        {
            if (zMasks != null || chip.OutputPins.Length!=1 || chip.InputPins.Length is <1 or >2 ||
                chip.InputPins.Any(p=>p.Width!=outputBits)) return null;
            int mask = (1<<outputBits)-1;
            foreach (string op in chip.InputPins.Length==1 ? new[]{"NOT"} : new[]{"AND","OR","XOR","NAND","NOR","XNOR"})
            {
                int row=0;
                for (;row<rowCount;row++)
                    if (Read(values,row*outputBits,outputBits) != (Compute(op,(uint)(row&mask),(uint)(row>>outputBits)) & mask)) break;
                if (row==rowCount) return op;
            }
            return null;
        }

        static uint Compute(string op, uint a, uint b) => op switch
        {
            "NOT"=>~a, "AND"=>a&b, "OR"=>a|b, "XOR"=>a^b, "NAND"=>~(a&b), "NOR"=>~(a|b), _=>~(a^b)
        };

        static uint Read(byte[] data,int start,int width)
        {
            int i=start>>3, shift=start&7;
            int bits=data[i];
            if (shift+width>8) bits |= data[i+1]<<8;
            return (uint)((bits>>shift)&((1<<width)-1));
        }

        internal bool Apply(SimChip c, bool direct)
        {
            int index=0, shift=0;
            foreach (var p in c.InputPins)
            {
                uint mask = (1u<<p.Width)-1;
                if (zPolicy!="data" && (p.State & ~mask)!=0) return false;
                index |= ((int)p.State & (int)mask)<<shift;
                shift += p.Width;
            }
            if (direct && directOp!=null)
            {
                c.OutputPins[0].State=Compute(directOp,c.InputPins[0].State,c.InputPins.Length==2 ? c.InputPins[1].State : 0)&((1u<<outputBits)-1);
                return true;
            }
            int bit=index*outputBits;
            foreach (var p in c.OutputPins)
            {
                p.State=Read(values,bit,p.Width) | (zMasks==null ? 0 : Read(zMasks,bit,p.Width)<<16);
                bit+=p.Width;
            }
            return true;
        }
    }

    // No readiness counters, clock, RNG, or calls into the live simulator's scheduler.
    internal sealed class PureProgram
    {
        internal readonly (SimChip chip, SimPin[] send)[] Code;
        public PureProgram(SimChip root,bool lowerBasic=false)
        {
            var list = new List<(SimChip,SimPin[])>();
            void Emit(SimChip c)
            {
                bool basic=lowerBasic && c!=root && c.Template.BinarySafe && c.Template.Table?.outputBits==1 &&
                    c.Template.Table.directOp is "AND" or "OR" or "XOR" or "NOT" or "NAND";
                if (c.IsBuiltin || basic) list.Add((c,c.OutputPins));
                else
                {
                    list.Add((null,c.InputPins));
                    var children = c.SubChips.OrderBy(x=>x.CreationIndex).ToArray();
                    foreach (int i in c.Template.Order) Emit(children[i]);
                    if (c!=root) list.Add((null,c.OutputPins));
                }
            }
            Emit(root);
            Code=list.ToArray();
        }

        internal void Run()
        {
            foreach (var op in Code)
            {
                if (op.chip!=null) Simulator.ProcessBuiltinChip(op.chip);
                foreach (var p in op.send)
                    foreach (var dest in p.ConnectedTargetPins) dest.Copy(p);
            }
        }
    }

    internal sealed class DefinitionCompiler
    {
        readonly ChipLibrary library;
        readonly Dictionary<ChipDescription,Definition> known = new();
        readonly List<string> path = new();
        readonly ArtifactCache cache;
        internal DefinitionCompiler(ChipLibrary library, string directory)
        {
            this.library = library;
            cache = new ArtifactCache(directory);
        }

        internal void Invalidate(string changed)
        {
            var visited=new HashSet<string>(ChipDescription.NameComparer);
            var pending=new Queue<string>();
            pending.Enqueue(changed);
            while(pending.Count>0)
            {
                string name=pending.Dequeue();
                if(!visited.Add(name)) continue;
                if(library.TryGetChipDescription(name,out var d)) known.Remove(d);
                foreach(var parent in library.GetDirectParentChips(name)) pending.Enqueue(parent.Name);
            }
        }

        public Definition Compile(ChipDescription d, bool persist = true)
        {
            if (known.TryGetValue(d,out var ready)) return ready;
            if (path.Contains(d.Name,ChipDescription.NameComparer))
                throw new InvalidDataException("Recursive definition: "+string.Join(" -> ",path)+" -> "+d.Name);
            path.Add(d.Name);
            try
            {
                var def = new Definition { Source=d };
                def.Children = d.SubChips.Select(x=>Compile(library.GetChipDescription(x.Name))).ToArray();
                def.Hash = ArtifactCache.Graph(d,def.Children,out string source);
                if (d.ChipType != ChipType.Custom)
                {
                    def.Route = IsRoute(d.ChipType);
                    def.Pure = def.Route || d.ChipType is ChipType.Nand or ChipType.TriStateBuffer;
                    def.BinarySafe = d.ChipType == ChipType.Nand;
                    def.Delay = def.History = def.Route ? 0 : 1;
                }
                else
                {
                    Analyze(def);
                    bool saved = persist && library.TryGetChipDescription(d.Name ?? "",out var original) && original==d;
                    if (def.Pure && !def.Route && d.InputPins.Sum(p=>(int)p.BitCount)<=16 && d.OutputPins.Length>0)
                    {
                        def.Table = saved ? cache.ReadTable(def,source) : null;
                        if (def.Table == null)
                        {
                            var scratch = Instantiate(def,-1,null);
                            def.Table = TruthTable.Create(scratch,def);
                            if (def.Table != null && def.Table.snapshotStrategy=="timed" && def.Delay>1)
                                def.Table.startupEvents = SnapshotReference.Startup(Instantiate(def,-1,null),def.Delay);
                            if (saved && def.Table!=null) cache.WriteTable(def,source);
                        }
                        if (def.Table?.directOp!=null) def.Delay=def.History=1;
                    }
                    if (saved)
                    {
                        def.Storage=cache;
                        def.SourceHash=source;
                        cache.Link(def,source);
                    }
                }
                if (persist) known[d]=def;
                return def;
            }
            finally { path.RemoveAt(path.Count-1); }
        }

        internal static bool IsRoute(ChipType type) =>
            type is >= ChipType.Merge_1To4Bit and <= ChipType.Split_8To1Bit || ChipTypeHelper.IsBusOriginType(type) || ChipTypeHelper.IsBusTerminusType(type);

        static void Analyze(Definition def)
        {
            var d=def.Source;
            int n=def.Children.Length;
            var nodes=new Dictionary<int,int>();
            var ports=new Dictionary<(int,int), (int width,bool source,int slot)>();
            var layout=new List<int[]>();
            void Add(int id,int owner,PinDescription p,bool source)
            {
                if (p.BitCount is not (PinBitCount.Bit1 or PinBitCount.Bit4 or PinBitCount.Bit8) ||
                    !ports.TryAdd((id,owner<0 ? 0 : p.ID),((int)p.BitCount,source,layout.Count)))
                    throw new InvalidDataException($"{d.Name}: invalid pin {id}/{p.ID}");
                layout.Add(new[]{id,p.ID,(int)p.BitCount,source?1:0});
            }
            foreach (var p in d.InputPins) { nodes.Add(p.ID,-1); Add(p.ID,-1,p,true); }
            foreach (var p in d.OutputPins) { nodes.Add(p.ID,-1); Add(p.ID,-1,p,false); }
            for (int i=0;i<n;i++)
            {
                int id=d.SubChips[i].ID;
                nodes.Add(id,i);
                var child=def.Children[i].Source;
                foreach (var p in child.InputPins) Add(id,i,p,false);
                foreach (var p in child.OutputPins) Add(id,i,p,true);
            }
            def.Ports=layout.ToArray();
            def.Routes=new int[d.Wires.Length][];
            int route=0;
            var indegree=new int[n];
            var edges=new List<int>[n];
            for(int i=0;i<n;i++) edges[i]=new List<int>();
            var driven=new HashSet<(int,int)>();
            bool pure=def.Children.All(c=>c.Pure), uniform=true;
            int[] depth=Enumerable.Repeat(-1,n+1).ToArray();
            var outputDepth=new int[d.OutputPins.Length];
            var outputIndex=new Dictionary<int,int>();
            for(int i=0;i<outputDepth.Length;i++) outputIndex.Add(d.OutputPins[i].ID,i);
            var exits=new List<(int source,int pin)>();
            foreach (var w in d.Wires)
            {
                var a=w.SourcePinAddress; var b=w.TargetPinAddress;
                var key=(b.PinOwnerID,b.PinID);
                if (!ports.TryGetValue((a.PinOwnerID,a.PinID),out var src) || !ports.TryGetValue(key,out var dst)
                    || !src.source || dst.source || src.width!=dst.width)
                    throw new InvalidDataException($"{d.Name}: invalid wire {a} -> {b}");
                def.Routes[route++]=new[]{src.slot,dst.slot};
                if (!driven.Add(key)) pure=false;
                int from=nodes[a.PinOwnerID], to=nodes[b.PinOwnerID];
                if (to<0)
                {
                    exits.Add((from,outputIndex[b.PinOwnerID]));
                    to=n;
                }
                if (from>=0)
                {
                    edges[from].Add(to);
                    if(to<n) indegree[to]++;
                }
                else depth[to]=0;
            }
            var order=new List<int>();
            var queue=new Queue<int>();
            def.Levels=new int[n];
            for(int i=0;i<n;i++) if(indegree[i]==0) queue.Enqueue(i);
            while(queue.Count>0)
            {
                int i=queue.Dequeue();
                order.Add(i);
                var child=def.Children[i];
                int start=Math.Max(0,depth[i]);
                int end=start+child.Delay;
                if (!child.Route && (child.Delay<=0 || child.OutputDelays!=null)) uniform=false;
                def.Levels[i]=end;
                def.History=Math.Max(def.History,start+child.History);
                foreach(int j in edges[i])
                {
                    if (j<n && depth[j]>=0 && depth[j]!=end) uniform=false;
                    depth[j]=Math.Max(depth[j],end);
                    if (j<n && --indegree[j]==0) queue.Enqueue(j);
                }
            }
            def.Cyclic=order.Count!=n;
            def.Components=def.Cyclic ? Components(edges) : Enumerable.Range(0,n).ToArray();
            def.Pure=pure && !def.Cyclic;
            def.Route=def.Pure && def.Children.All(c=>c.Route);
            def.BinarySafe=def.Pure && def.Children.All(c=>c.BinarySafe) && !d.Wires.Any(w=>nodes[w.SourcePinAddress.PinOwnerID]<0 && nodes[w.TargetPinAddress.PinOwnerID]<0);
            // Different outputs can have separate deadlines. A reconvergence
            // within a single output, or a zero-delay tap, stays in the flat plan.
            foreach(var (source,pin) in exits) outputDepth[pin]=source<0 ? 0 : def.Levels[source];
            if(uniform && def.Pure && outputDepth.Length>0 && outputDepth.All(t=>t>0))
            {
                def.Delay=outputDepth.Max();
                if(outputDepth.Any(t=>t!=def.Delay)) def.OutputDelays=outputDepth;
            }
            def.Order=order.ToArray();
        }

        // Kosaraju on local instance indices. Ignore the external output sentinel.
        static int[] Components(List<int>[] edges)
        {
            int n=edges.Length;
            var incoming=Enumerable.Range(0,n).Select(_=>new List<int>()).ToArray();
            for(int i=0;i<n;i++) foreach(int j in edges[i]) if(j<n) incoming[j].Add(i);
            var seen=new bool[n];
            var order=new Stack<int>();
            var work=new Stack<int>();
            for(int i=0;i<n;i++)
            {
                work.Push(i);
                while(work.Count>0)
                {
                    int j=work.Pop();
                    if(j<0) { order.Push(~j); continue; }
                    if(seen[j]) continue;
                    seen[j]=true;
                    work.Push(~j);
                    foreach(int k in edges[j]) if(k<n) work.Push(k);
                }
            }
            var component=Enumerable.Repeat(-1,n).ToArray();
            while(order.Count>0)
            {
                int root=order.Pop();
                work.Push(root);
                while(work.Count>0)
                {
                    int j=work.Pop();
                    if(component[j]>=0) continue;
                    component[j]=root;
                    foreach(int k in incoming[j]) work.Push(k);
                }
            }
            return component;
        }

        // Only the deletion/relink path supplies an old tree. Consume unchanged
        // instances in place at a stopped batch boundary, retaining their queues,
        // memory, internal connections and ordering without spending RNG draws.
        public static SimChip Instantiate(Definition def,int id,uint[] state,SimChip previous=null)
        {
            var d=def.Source;
            var children=def.Children.Length==0 ? Array.Empty<SimChip>() : new SimChip[def.Children.Length];
            for(int i=0;i<children.Length;i++)
            {
                var sub=d.SubChips[i];
                var old=previous?.TryGetSubChipFromID(sub.ID).chip;
                if(old?.Template!=null && old.Template.Hash==def.Children[i].Hash)
                {
                    old.numConnectedInputs=old.numInputsReady=0;
                    foreach(var pin in old.InputPins) pin.numInputConnections=0;
                    foreach(var pin in old.OutputPins) pin.ConnectedTargetPins=Array.Empty<SimPin>();
                    children[i]=old;
                }
                else
                {
                    if(old?.Template!=null && !ChipDescription.NameMatch(old.Template.Source.Name,sub.Name)) old=null;
                    children[i]=Instantiate(def.Children[i],sub.ID,sub.InternalData,old);
                }
            }
            bool rom=d.ChipType==ChipType.Rom_256x16;
            var c=new SimChip(d,id,rom ? null : state,children) { Template=def };
            if(rom) c.ShareRom(def.Rom(state));
            if(def.Routes is { Length: >0 })
            {
                var slots=new SimPin[def.Ports.Length];
                int offset=0;
                void Bind(SimChip node)
                {
                    foreach(var p in node.InputPins) slots[offset++]=p;
                    foreach(var p in node.OutputPins) slots[offset++]=p;
                }
                Bind(c);
                foreach(var child in children) Bind(child);
                foreach(var pair in def.Routes)
                {
                    var from=slots[pair[0]];
                    var to=slots[pair[1]];
                    from.Fanout++;
                    if(++to.numInputConnections==1 && to.isInput) to.parentChip.numConnectedInputs++;
                }
                foreach(var pair in def.Routes)
                {
                    var from=slots[pair[0]];
                    if(from.ConnectedTargetPins.Length==0) from.ConnectedTargetPins=new SimPin[from.Fanout];
                    from.ConnectedTargetPins[from.ConnectedTargetPins.Length-from.Fanout--]=slots[pair[1]];
                }
            }
            if(previous!=null)
                foreach(var child in children)
                    foreach(var pin in child.InputPins)
                        if(pin.numInputConnections==0) pin.Reset(false);
            return c;
        }
    }
}
