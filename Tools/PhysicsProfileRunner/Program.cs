using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

// VSTest owns long-lived pool workers for communication. A separate process is
// necessary to give the physics scheduler an actual one/six-worker pool limit.
if (args.Length < 3 || args[1] is not ("fixture" or "grid" or "grid-physics"))
{
    Console.Error.WriteLine("Usage: PhysicsProfileRunner <Shared.IntegrationTests bin directory> fixture <pile:true|false> <workers> | grid <sleeping-grids> | grid-physics unused <workers>");
    return 2;
}

try
{
    var source = Path.GetFullPath(args[0]);
    AssemblyLoadContext.Default.Resolving += (_, name) =>
    {
        var file = Path.Combine(source, name.Name + ".dll");
        return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
    };
    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(source, "Robust.Shared.IntegrationTests.dll"));
    var type = assembly.GetType("Robust.UnitTesting.Shared.Physics.FixtureMoveProfileTests", true)!;
    var profile = Activator.CreateInstance(type)!;
    if (args[1] != "grid")
    {
        if (args.Length != 4 || !int.TryParse(args[3], out var workers) || workers < 1)
            throw new ArgumentException("Specify a positive worker count.");
        ThreadPool.GetMinThreads(out _, out var minIo);
        ThreadPool.GetMaxThreads(out _, out var maxIo);
        if (!ThreadPool.SetMinThreads(workers, minIo) || !ThreadPool.SetMaxThreads(workers, maxIo))
            throw new InvalidOperationException("Cannot enforce worker count.");
        Console.WriteLine("PHYSICS_PROFILE_HOST " + JsonSerializer.Serialize(new
        {
            runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            logicalProcessors = Environment.ProcessorCount, workers,
            preparationOverride = Environment.GetEnvironmentVariable("DL_FIXTURE_PREPARATION_OVERRIDE"),
            reuseOverride = Environment.GetEnvironmentVariable("DL_GRID_REUSE_OVERRIDE"),
        }));
        if (args[1] == "fixture")
            type.GetMethod("PreparedBounds")!.Invoke(profile, new object[] {bool.Parse(args[2]), workers});
        else
            type.GetMethod("GridCandidateReuse")!.Invoke(profile, new object[] {workers});
    }
    else
        type.GetMethod("GridSubstepScan")!.Invoke(profile, new object[] {int.Parse(args[2])});
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error is TargetInvocationException { InnerException: { } inner } ? inner : error);
    return 1;
}
