using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AdmisionBiometrica.Services;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class ExamOperatorWindow : Window
{
    internal static string BundledRoster
    {
        get
        {
            string sqlite = Path.Combine(AppContext.BaseDirectory, "padron-examen.sqlite");
            return File.Exists(sqlite) ? sqlite : Path.Combine(AppContext.BaseDirectory, "padron-examen.zip");
        }
    }
    private readonly ScannerService _scanner = new();
    private ExamTransferPackage? _package;
    private string? _doorDni;
    private bool _busy;

    public ExamOperatorWindow()
    {
        InitializeComponent();
        Closing += (_, args) => { if (_busy) args.Cancel = true; };
        Closed += (_, _) =>
        {
            _scanner.Dispose();
        };
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Contenido.IsEnabled = false;
        Estado.Text = "Procesando…";
        try { await action(); }
        catch (CryptographicException) { Estado.Text = "No se pudo abrir el padrón. Verifica tu usuario y clave local."; }
        catch (Exception ex) { Estado.Text = ex.Message; }
        finally
        {
            _busy = false;
            Contenido.IsEnabled = true;
        }
    }

    private void RequireCredentials()
    {
        if (string.IsNullOrWhiteSpace(Usuario.Text) || Clave.Password.Length == 0)
            throw new InvalidOperationException("Ingrese su usuario y clave local.");
    }

    private async void AbrirPadron_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            RequireCredentials();
            string path = BundledRoster;
            if (!File.Exists(path))
            {
                var directory = Path.Combine(ExamTransferPackage.LocalStorage, "padrones");
                var dialog = new OpenFileDialog { Filter = "Padrón de examen (*.sqlite;*.zip)|*.sqlite;*.zip",
                    InitialDirectory = Directory.Exists(directory) ? directory : "" };
                if (dialog.ShowDialog(this) != true) { Estado.Text = ""; return; }
                path = dialog.FileName;
            }
            string user = Usuario.Text;
            string password = Clave.Password;
            _package = await Task.Run(() => new ExamTransferPackage(path, user, password, ExamTransferPackage.LocalStorage));
            App.BeginOfflineExam(_package);
            var main = new MainWindow();
            Application.Current.MainWindow = main;
            Application.Current.ShutdownMode = ShutdownMode.OnMainWindowClose;
            main.Show();
            Close();
        });
    }

    private void AbrirAsistencia()
    {
        Clave.Clear();
        Acceso.Visibility = Visibility.Collapsed;
        Asistencia.Visibility = Visibility.Visible;
        ActualizarResumen();
    }

    private void Dni_TextChanged(object sender, TextChangedEventArgs e)
    {
        _doorDni = null;
        if (ConfirmarPuerta is not null) ConfirmarPuerta.IsEnabled = false;
    }

    private void LimpiarPostulante()
    {
        Postulante.Text = Detalle.Text = "";
        Foto.Source = Captura.Source = null;
        _doorDni = null;
        ConfirmarPuerta.IsEnabled = false;
    }

    private async void ConsultarDni_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(() =>
        {
            string dni = Dni.Text.Trim();
            LimpiarPostulante();
            if (!ExamTransferPackage.IsDni(dni)) throw new InvalidOperationException("Ingrese un DNI de ocho dígitos.");
            if (_package is not { } package) return Task.CompletedTask;
            var person = package.Find(dni);
            Mostrar(person);
            if (person.Incidente) throw new InvalidOperationException("El postulante tiene un incidente de identidad pendiente.");
            _doorDni = dni;
            ConfirmarPuerta.IsEnabled = true;
            Estado.Text = "Inscripción confirmada. Verifique la identidad para registrar el ingreso.";
            return Task.CompletedTask;
        });
    }

    private async void Puerta_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(() =>
        {
            if (_package is not { } package || _doorDni is not { } dni || dni != Dni.Text.Trim())
                return Task.CompletedTask;
            bool registered = package.SaveAttendance(dni, "puerta");
            Dni.Clear();
            Estado.Text = registered ? "Ingreso registrado." : "El ingreso ya estaba registrado.";
            ActualizarResumen();
            return Task.CompletedTask;
        });
    }

    private async void Huella_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            if (_package is not { } package) return;
            LimpiarPostulante();
            var capture = await ScanHelper.ScanAsync(_scanner, Captura, Escanear, this);
            if (capture is null) { Estado.Text = "Captura no completada."; return; }
            var dni = Dni.Text.Trim();
            var match = await Task.Run(() => package.Identify(capture, dni));
            Mostrar(package.Find(match.Dni));
            Estado.Text = package.SaveAttendance(match.Dni, "biometrica", match.Print, capture)
                ? "Identidad verificada y asistencia guardada en esta PC." : "La asistencia biométrica ya estaba registrada.";
            Dni.Clear();
            ActualizarResumen();
        });
    }

    private async void Exportar_Click(object sender, RoutedEventArgs e)
    {
        if (_package is not { } package) return;
        var dialog = new SaveFileDialog { Filter = "Huellas de examen (*.zip)|*.zip",
            FileName = $"huellas-examen-{package.Info.Usuario}.zip" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            await Task.Run(() => package.ExportResults(dialog.FileName));
            Estado.Text = "Huellas biométricas verificadas del examen exportadas. Entrega el ZIP al administrador.";
        });
    }

    private void Mostrar(ExamTransferPackage.Candidate person) =>
        Mostrar(person.Dni, person.Nombres, person.Programa, person.Pabellon, person.Aula, person.FotoB64);

    private void Mostrar(string dni, string name, string program, string building, string room, string? photo)
    {
        Postulante.Text = name;
        Detalle.Text = $"DNI {dni} · INSCRITO\n{program}\n{building} · {room}";
        Foto.Source = null;
        if (string.IsNullOrEmpty(photo))
        {
            Detalle.Text += "\nFoto no disponible.";
            return;
        }
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(photo));
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            Foto.Source = image;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException) { }
    }

    private void ActualizarResumen() =>
        Resumen.Text = _package is { } package ? $"{package.AttendanceCount:N0} asistencias en esta PC" : "";
}
