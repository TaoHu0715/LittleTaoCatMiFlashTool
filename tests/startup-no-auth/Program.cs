using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = FindRepositoryRoot();
var appPath = Path.Combine(root, "源码", "App.xaml.cs");
var appText = File.ReadAllText(appPath);
var mainPath = Path.Combine(root, "源码", "MainWindow.xaml.cs");
var mainText = File.ReadAllText(mainPath);

Check(!File.Exists(Path.Combine(root, "源码", "Services", "AuthGate.cs")),
    "The startup password verifier must not ship.");
Check(!File.Exists(Path.Combine(root, "源码", "App.Startup.cs")),
    "The authentication overlay coordinator must not ship.");
foreach (var removed in new[]
{
    "InitializeStartupAuthentication", "ShowAuthDialogAsync", "ShowLockedDialogAsync",
    "UninstallSelfAsync", "AuthGate", "PasswordBox", "startupAuthentication"
})
{
    Check(!appText.Contains(removed, StringComparison.OrdinalIgnoreCase),
        $"Startup source still contains removed authentication behavior: {removed}");
}

var appTree = CSharpSyntaxTree.ParseText(appText, path: appPath);
Check(!appTree.GetDiagnostics().Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
    "Application startup source must parse.");
var appClass = appTree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
    .Single(c => c.Identifier.Text == "App");
var launch = appClass.Members.OfType<MethodDeclarationSyntax>()
    .Single(m => m.Identifier.Text == "OnLaunched");
Check(launch.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => IsCall(i, "Activate")),
    "The application window must launch directly.");
Check(launch.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => IsCall(i, "StartBackgroundServices")),
    "Normal background services must still start.");

var mainTree = CSharpSyntaxTree.ParseText(mainText, path: mainPath);
Check(!mainTree.GetDiagnostics().Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
    "Main window source must parse.");
var mainClass = mainTree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
    .Single(c => c.Identifier.Text == "MainWindow");
var constructor = mainClass.Members.OfType<ConstructorDeclarationSyntax>().Single();
Check(!constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>()
    .Any(a => a.Left.ToString() == "Nav.IsEnabled" && a.Right.ToString() == "false"),
    "The navigation must not remain blocked behind a startup gate.");
Check(constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>()
    .Any(a => a.Left.ToString() == "Nav.SelectedItem"),
    "The default page must be selected during normal window startup.");

Console.WriteLine("PASS: Startup authentication is absent and the main window initializes normally.");

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "源码", "App.xaml.cs")))
        directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}

static bool IsCall(InvocationExpressionSyntax invocation, string name) => invocation.Expression switch
{
    IdentifierNameSyntax identifier => identifier.Identifier.Text == name,
    MemberAccessExpressionSyntax member => member.Name.Identifier.Text == name,
    MemberBindingExpressionSyntax member => member.Name.Identifier.Text == name,
    _ => false
};

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
