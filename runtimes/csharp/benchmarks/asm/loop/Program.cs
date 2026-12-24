// loop <Nino.Benchmark.dll> <Class> <Method> <seconds>: calls one benchmark method in a loop and prints the best and the
// median time per call. "WARM <pid>" is printed once the method has had three seconds to tier up: sample from there.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

string assembly = Path.GetFullPath(args[0]), directory = Path.GetDirectoryName(assembly)!;
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(directory, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
var type = AssemblyLoadContext.Default.LoadFromAssemblyPath(assembly).GetTypes().FirstOrDefault(t => t.Name == args[1])
    ?? throw new ArgumentException($"no benchmark class {args[1]}");
// PAD=n moves everything the class allocates by n bytes: a difference between two builds that a sweep of 0 to 56 also
// shows within one build is the data's place in a cache line, not the code.
var pad = new byte[int.Parse(Environment.GetEnvironmentVariable("PAD") ?? "0")];
object instance = Activator.CreateInstance(type)!;
foreach (var setup in type.GetMethods().Where(m => m.GetCustomAttributes().Any(a => a.GetType().Name == "GlobalSetupAttribute")))
    setup.Invoke(instance, null);

var method = type.GetMethod(args[2]) ?? throw new ArgumentException($"{args[1]} has no method {args[2]}");
object? target = method.IsStatic ? null : instance;
Func<object?> call;
if (method.ReturnType == typeof(void))
{
    var action = method.CreateDelegate<Action>(target);
    call = () => { action(); return null; };
}
else if (method.ReturnType == typeof(int))
{
    var count = method.CreateDelegate<Func<int>>(target);
    call = () => { count(); return null; };
}
else
    call = method.CreateDelegate<Func<object?>>(target);

double seconds = double.Parse(args[3]);
var clock = Stopwatch.StartNew();
var times = new List<double>();
object? last = null;
for (long n = 1; clock.Elapsed.TotalSeconds < seconds;)
{
    long start = Stopwatch.GetTimestamp();
    for (long i = 0; i < n; i++)
        last = call();
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (ms < 50)
        n *= 2;
    else if (clock.Elapsed.TotalSeconds > 3)
    {
        if (times.Count == 0)
            Console.WriteLine($"WARM {Environment.ProcessId}");
        times.Add(ms / n * 1e6);
    }
}
GC.KeepAlive(last);
times.Sort();
Console.WriteLine($"{args[2]} best {times[0]:F0} ns median {times[times.Count / 2]:F0} ns");
GC.KeepAlive(pad);
