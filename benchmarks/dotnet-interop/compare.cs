#:property PublishAot=false
// Run from the repository root after compiling the three scripts (see README).
using System.Diagnostics;
using System.Reflection;

var values = Enumerable.Range(1, 1024).Select(n => (long)n).ToArray();
var workloads = new List<(string Name, Func<long, long> Run)>();

void Add(string name, Func<long, long> reference)
{
    var assembly = Assembly.LoadFrom($"out/interop-perf/{name}.dll");
    var run = assembly.GetType("FScript.Generated.Program")!.GetMethod("Run")!;
    workloads.Add(($"{name} FScript", (Func<long, long>)run.Invoke(null, null)!));
    workloads.Add(($"{name} C#", reference));
}

Add("sum", n => n + values.Sum());
Add("reverse", n =>
{
    long sum = 0;
    foreach (var item in Enumerable.Reverse(values).ToArray()) sum += item;
    return n + sum;
});
Add("collections", n => n + Enumerable.Reverse(values).ToArray().Sum());
workloads.Add(("backwards C#", n =>
{
    long sum = 0;
    for (int i = values.Length - 1; i >= 0; i--) sum = checked(sum + values[i]);
    return n + sum;
}));

const int iterations = 30000;
const long expected = iterations * 524800L + iterations * (iterations - 1L) / 2;
var results = workloads.ToDictionary(w => w.Name, _ => new List<(double Cpu, long Bytes)>());
using var process = Process.GetCurrentProcess();
var random = new Random(42);
for (int round = 0; round < 9; round++)
{
    foreach (var (name, run) in workloads.OrderBy(_ => random.Next()))
    {
        long total = 0;
        var start = process.TotalProcessorTime;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++) total += run(i);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var cpu = process.TotalProcessorTime - start;
        if (total != expected) throw new InvalidOperationException(name);
        if (round >= 2) results[name].Add((cpu.TotalNanoseconds / iterations, allocated / iterations));
    }
}

Console.WriteLine("Median process CPU and managed allocations per invocation");
foreach (var (name, samples) in results)
{
    var cpu = samples.Select(s => s.Cpu).Order().ElementAt(samples.Count / 2);
    var bytes = samples.Select(s => s.Bytes).Order().ElementAt(samples.Count / 2);
    Console.WriteLine($"{name,-22} {cpu,8:F1} ns {bytes,8} B");
}
