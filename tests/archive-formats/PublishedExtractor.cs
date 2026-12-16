using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using RomExtractor.Services;

internal sealed class PublishedExtractor
{
    private readonly MethodInfo _direct;
    private readonly MethodInfo _flash;
    private readonly MethodInfo _legacy;
    private readonly Type _passwordError;

    public PublishedExtractor(string appDirectory)
    {
        var directory = Path.GetFullPath(appDirectory);
        var context = new PublishedLoadContext(directory);
        var assembly = context.LoadFromAssemblyPath(Path.Combine(directory, "RomExtractor.dll"));
        var archive = assembly.GetType("RomExtractor.Services.ArchiveExtractor", throwOnError: true)!;
        var multiFormat = assembly.GetType("RomExtractor.Services.MultiFormatArchiveExtractor", throwOnError: true)!;
        _passwordError = assembly.GetType("RomExtractor.Services.ArchivePasswordException", throwOnError: true)!;
        _direct = multiFormat.GetMethod("ExtractAsync") ?? throw new MissingMethodException(multiFormat.FullName, "ExtractAsync");
        _flash = archive.GetMethod("ExtractFlashPackageWithPasswordAsync") ?? throw new MissingMethodException(archive.FullName, "ExtractFlashPackageWithPasswordAsync");
        _legacy = archive.GetMethod("ExtractFlashPackageAsync") ?? throw new MissingMethodException(archive.FullName, "ExtractFlashPackageAsync");
    }

    public bool IsPasswordError(Exception error) => _passwordError.IsInstanceOfType(error);

    public async Task ExtractAsync(string path, string destination, string? password,
        Action<ArchiveExtractor.ProgressInfo> progress, Action<string>? log, CancellationToken cancellation,
        bool flashPackage, bool legacy = false)
    {
        var method = legacy ? _legacy : flashPackage ? _flash : _direct;
        var callbackType = method.GetParameters()[legacy ? 2 : 3].ParameterType;
        var argument = Expression.Parameter(callbackType.GenericTypeArguments[0]);
        var constructor = typeof(ArchiveExtractor.ProgressInfo).GetConstructors().Single();
        var converted = Expression.New(constructor, constructor.GetParameters().Select(parameter =>
            Expression.Property(argument, parameter.Name!)));
        var invoke = Expression.Invoke(Expression.Constant(progress), converted);
        var callback = Expression.Lambda(callbackType, invoke, argument).Compile();
        var parameters = legacy
            ? new object?[] { path, destination, callback, log, cancellation }
            : new object?[] { path, destination, password, callback, log, cancellation };
        Task task;
        try { task = (Task)method.Invoke(null, parameters)!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
        await task;
    }

    private sealed class PublishedLoadContext(string directory) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // Resolve archive libraries from the payload under test rather than the test runner.
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
