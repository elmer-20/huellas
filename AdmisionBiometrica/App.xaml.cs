using System.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace AdmisionBiometrica;

public partial class App : Application
{
    public static string AuthToken { get; set; } = "";
    private static string _examToken = "";
    private static DateTimeOffset _examTokenExpires;
    public static string ExamToken
    {
        get => _examToken;
        set
        {
            _examToken = value;
            _examTokenExpires = DateTimeOffset.UtcNow.AddMinutes(715);
        }
    }
    public static bool HasExamSession => _examToken.Length > 0 && DateTimeOffset.UtcNow < _examTokenExpires;
    public static string ExamSessionError { get; set; } = "";
    public static string UserName { get; set; } = "";
    public static string UserEmail { get; set; } = "";
    public static int UserRol { get; set; } = 0;
    public static bool PhotoPublicKeyRegistered { get; set; }
        public static Services.SqliteService Sqlite { get; private set; } = null!;
    public static System.IServiceProvider Services { get; private set; } = null!;

    private static void StartupLog(string msg)
    {
        try
        {
            var dir = System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "AdmisionBiometrica");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "startup.log"), $"{DateTime.Now:HH:mm:ss} {msg}\n");
        } catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupLog("inicio");
        DispatcherUnhandledException += (s,ev) => { StartupLog("unhandled: " + ev.Exception.Message); MessageBox.Show($"Error no controlado: {ev.Exception.Message}\n{ev.Exception.StackTrace}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); ev.Handled = true; };
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnStartup(e);

        // Login primero: no espera a SQLite (antes el login tardaba ~70s por la migración)
        StartupLog("login show");
        var login = new LoginWindow();
        login.ShowDialog();
        StartupLog("login done");

        if (login.IsAuthenticated)
        {
            AuthToken = login.AuthToken;
            UserName = login.UserName;
            UserEmail = login.UserEmail;
            UserRol = login.UserRol;

            var sc = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            sc.AddSingleton<Services.SqliteService>(_ => new Services.SqliteService());
            sc.AddSingleton<Contracts.IBiometricApi, Services.BiometricApiAdapter>();
            sc.AddTransient<ViewModels.RegistroViewModel>();
            StartupLog("build DI");
            Services = sc.BuildServiceProvider();
            StartupLog("init sqlite");
            Sqlite = Services.GetRequiredService<Services.SqliteService>();
            StartupLog("sqlite ok");

            var main = new MainWindow();
            MainWindow = main;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            main.Show();
        }
        else
        {
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Sqlite?.Dispose();
        base.OnExit(e);
    }
}
