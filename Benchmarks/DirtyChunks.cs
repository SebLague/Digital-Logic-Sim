#:property PublishAot=false
#:property NuGetAudit=false
// Standalone .NET 10 benchmark. No Unity packages or project writes.
// DOTNET_TieredCompilation=0 dotnet run -c Release --file Benchmarks/DirtyChunks.cs
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.WriteLine($"{Environment.Version} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
Console.WriteLine("case,N,changes,layout,active,heap_us,flat_us,binary_us,tree64_us,fifo_us,full_us");
foreach (int n in new[] { 4096, 65536, 262144 })
{
    foreach (int k in new[] { 0, 1, 16, 64, n / 100, n / 10, n })
        Compare(n, k, false, false);
    Compare(n, 64, true, false);
    Compare(n, n / 100, true, false);
}
foreach (int k in new[] { 1, 16, 64, 512, 2048 })
    Compare(65536, k, false, true);
Compare(65536, 64, true, true);
Compare(262144, 1, false, true);
Compare(262144, 16, false, true);

static void Compare(int n, int changes, bool clustered, bool circuit)
{
    const int rounds = 9;
    int width = circuit ? n / 16 : n;
    var random = new Random(137 + changes);
    int[] ids = Enumerable.Range(0, width).ToArray();
    int[][] traces = new int[16][];
    for (int i = 0; i < traces.Length; i++)
    {
        if (clustered)
        {
            int start = random.Next(width - changes + 1);
            traces[i] = Enumerable.Range(start, changes).ToArray();
            random.Shuffle(traces[i]);
        }
        else
        {
            random.Shuffle(ids);
            traces[i] = ids[..changes];
        }
    }

    int chunks = n / 64;
    var runs = new List<Trial> {
        Create(new Heap(chunks)), Create(new Flat(chunks)),
        Create(new Binary(chunks)), Create(new Tree64(chunks))
    };
    if (circuit)
    {
        int[] fifo = new int[n];
        bool[] queued = new bool[n];
        runs.Add(new Trial(n, (state, _, tick) => FifoCircuit(state, traces[tick], width, fifo, queued)));
        runs.Add(Create(new Full()));
    }

    Trial Create<T>(T index) where T : struct, IIndex =>
        new Trial(n, (state, masks, tick) => circuit
            ? Circuit(ref index, state, masks, traces[tick], width)
            : Scheduler(ref index, masks, traces[tick]));

    // Compare every intermediate state, including after the input sequence wraps.
    long active = 0;
    for (int t = 0; t < 64; t++)
    {
        int expectedCount = 0;
        ulong expectedHash = circuit ? 0 : traces[t % traces.Length].Order().Aggregate(0UL, Mix);
        foreach (var run in runs)
        {
            var (count, hash) = run.Step(t % traces.Length);
            if (run == runs[0]) { expectedCount = count; active += count; }
            if ((run != runs[^1] || !circuit) && count != expectedCount)
                throw new Exception("Different number of events");
            if (!circuit && (count != changes || hash != expectedHash))
                throw new Exception("Wrong work order");
            if (run.Masks.Any(mask => mask != 0)) throw new Exception("Pending work");
        }
        if (circuit && runs.Any(run => !run.State.AsSpan().SequenceEqual(runs[^1].State)))
            throw new Exception("Circuit differs from full evaluation");
    }

    // Repeat each 16-tick XOR-toggle sequence twice to restore the initial state.
    foreach (var r in runs)
    {
        int ticks = 2 * traces.Length;
        while (r.Time(ticks) < 2000 && ticks < 524288) ticks *= 2;
        r.Ticks = ticks;
    }
    for (int j = 0; j < rounds; j++)
    for (int i = 0; i < runs.Count; i++)
    {
        var r = runs[(i + j) % runs.Count];
        r.Times.Add(r.Time(r.Ticks) / r.Ticks);
    }
    Console.WriteLine($"{(circuit ? "dag" : "marks")},{n},{changes},{(clustered ? "local" : "random")},{active/64.0:F1}," +
        string.Join(",", runs.Select(r => r.Times.Order().ElementAt(rounds / 2).ToString("F4"))) +
        (circuit ? "" : ",,"));
}

static ulong Mix(ulong a, int i) => unchecked(a * 1000003 + (uint)i + 1);

// All indexes use identical 64-bit leaves and emit ranks in ascending order.
// One index entry per nonempty leaf, including when two parents mark a child.
static void Mark<T>(ref T index, ulong[] masks, int i) where T : struct, IIndex
{
    int c = i >> 6;
    if (masks[c] == 0) index.Insert(c);
    masks[c] |= 1UL << (i & 63);
}

static (int, ulong) Scheduler<T>(ref T index, ulong[] masks, int[] inputs) where T : struct, IIndex
{
    foreach (int i in inputs) Mark(ref index, masks, i);
    int count = 0;
    ulong hash = 0;
    for (int c; (c = index.Take(masks)) >= 0;)
    {
        ulong bits = masks[c];
        masks[c] = 0;
        while (bits != 0)
        {
            hash = Mix(hash, c * 64 + BitOperations.TrailingZeroCount(bits));
            bits &= bits - 1;
            count++;
        }
    }
    return (count, hash);
}

// 16 layers. First layer copies input, others use two preceding signals.
// Each changed signal can wake two consumers. No same-leaf edges here.
static (int, ulong) Circuit<T>(ref T index, uint[] state, ulong[] masks,
    int[] inputs, int width) where T : struct, IIndex
{
    foreach (int i in inputs)
    {
        state[i] ^= 1;
        if (typeof(T) != typeof(Full)) Mark(ref index, masks, i);
    }
    int n = state.Length - width;
    if (typeof(T) == typeof(Full))
    {
        for (int i = 0; i < n; i++) state[width + i] = Gate(state, width, i);
        return (n, 0);
    }
    int count = 0;
    for (int c; (c = index.Take(masks)) >= 0;)
    {
        ulong bits = masks[c];
        masks[c] = 0;
        while (bits != 0)
        {
            int i = c * 64 + BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1;
            count++;
            uint result = Gate(state, width, i);
            int next = width + i;
            if (result == state[next]) continue;
            state[next] = result;
            if (next >= n) continue;
            Mark(ref index, masks, next);
            Mark(ref index, masks, next ^ Distance(next, width));
        }
    }
    return (count, 0);
}

// Per-gate FIFO is valid here because all edges go to exactly the next layer.
// It does not guarantee ascending rank for a general circuit.
static (int, ulong) FifoCircuit(uint[] state, int[] inputs, int width, int[] fifo, bool[] queued)
{
    int tail = 0;
    foreach (int i in inputs)
    {
        state[i] ^= 1;
        fifo[tail++] = i; // Input IDs are unique.
    }
    for (int head = 0; head < tail; head++)
    {
        int i = fifo[head];
        queued[i] = false;
        uint result = Gate(state, width, i);
        int next = width + i;
        if (result == state[next]) continue;
        state[next] = result;
        if (next >= queued.Length) continue;
        Enqueue(next);
        Enqueue(next ^ Distance(next, width));
    }
    return (tail, 0);

    void Enqueue(int i)
    {
        if (queued[i]) return;
        queued[i] = true;
        fifo[tail++] = i;
    }
}

static int Distance(int i, int width) => 1 << ((i / width - 1) % 12);
static uint Gate(uint[] s, int width, int i)
{
    if (i < width) return s[i];
    uint a = s[i], b = s[i ^ Distance(i, width)];
    uint op = ((uint)i * 2654435761u) >> 30;
    return op switch { 0 => a & b, 1 => a | b, _ => a ^ b };
}

sealed class Trial(int n, Func<uint[], ulong[], int, (int, ulong)> step)
{
    public readonly uint[] State = new uint[n + n / 16];
    public readonly ulong[] Masks = new ulong[n / 64];
    public readonly List<double> Times = new();
    public int Ticks;
    public (int, ulong) Step(int t) => step(State, Masks, t);
    public double Time(int ticks)
    {
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < ticks; i++) Step(i & 15);
        return Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }
}

interface IIndex
{
    void Insert(int chunk);
    int Take(ulong[] masks);
}

struct Full : IIndex
{
    public void Insert(int chunk) => throw new NotSupportedException();
    public int Take(ulong[] masks) => throw new NotSupportedException();
}

struct Heap(int n) : IIndex
{
    readonly PriorityQueue<int, int> heap = new(n);
    public void Insert(int c) => heap.Enqueue(c, c);
    public int Take(ulong[] masks) => heap.Count == 0 ? -1 : heap.Dequeue();
}

struct Flat(int n) : IIndex
{
    int min = n, max = -1;
    public void Insert(int c)
    {
        min = Math.Min(c, min);
        max = Math.Max(c, max);
    }
    public int Take(ulong[] masks)
    {
        while (min <= max)
        {
            int c = min++;
            if (masks[c] != 0) return c;
        }
        min = masks.Length;
        max = -1;
        return -1;
    }
}

// Benchmark sizes use a power of two leaves. Skip root descent for adjacent work.
struct Binary(int n) : IIndex
{
    readonly byte[] nodes = new byte[n * 2];
    int adjacent;
    public void Insert(int c)
    {
        for (int p = n + c; p > 0 && nodes[p] == 0; p >>= 1) nodes[p] = 1;
    }
    public int Take(ulong[] masks)
    {
        if (nodes[1] == 0) { adjacent = 0; return -1; }
        int p = 1;
        if (adjacent < n && masks[adjacent] != 0) p = n + adjacent;
        else while (p < n)
        {
            p *= 2;
            if (nodes[p] == 0) p++;
        }
        int c = p - n;
        adjacent = c + 1;
        while (p > 1)
        {
            nodes[p] = 0;
            if (nodes[p ^ 1] != 0) return c;
            p >>= 1;
        }
        nodes[1] = 0;
        return c;
    }
}

// Up to 64 * 64 chunks of 64 ranks. Each parent bit denotes a nonempty child.
struct Tree64(int n) : IIndex
{
    readonly ulong[] groups = new ulong[(n + 63) / 64];
    ulong root;
    public void Insert(int c)
    {
        int g = c >> 6;
        groups[g] |= 1UL << (c & 63);
        root |= 1UL << g;
    }
    public int Take(ulong[] masks)
    {
        if (root == 0) return -1;
        int g = BitOperations.TrailingZeroCount(root);
        ulong bits = groups[g];
        int c = g * 64 + BitOperations.TrailingZeroCount(bits);
        groups[g] = bits & (bits - 1);
        if (groups[g] == 0) root &= root - 1;
        return c;
    }
}
