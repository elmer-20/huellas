using System;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using AdmisionBiometrica;
using AdmisionBiometrica.Views;

internal static class Program
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var detect = typeof(ScannerService).GetMethod("ftrScanIsFingerPresent", BindingFlags.Static | BindingFlags.NonPublic)!;
            var parameters = detect.GetParameters();
            Check(parameters.Length == 2 && parameters[0].ParameterType == typeof(IntPtr) && parameters[1].ParameterType == typeof(IntPtr),
                "La firma nativa debe incluir handle y frameParameters para evitar corrupción de memoria.");
            Check(detect.GetCustomAttribute<DllImportAttribute>()!.CallingConvention == CallingConvention.StdCall,
                "La llamada nativa debe respetar StdCall del SDK.");
            if (Array.IndexOf(args, "--sensor") >= 0 || Array.IndexOf(args, "--sensor-empty") >= 0)
            {
                bool requireEmpty = Array.IndexOf(args, "--sensor-empty") >= 0;
                using var sensor = new ScannerService();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                string? error = null;
                int empty = 0, present = 0, captured = 0;
                sensor.CaptureContinuously(stop.Token, () => requireEmpty,
                    _ => { captured++; return Task.CompletedTask; }, message => error = message,
                    onPresenceSample: finger => { if (finger) present++; else empty++; });
                Check(error == null, "No se pudo probar el lector: " + error);
                Console.WriteLine($"Lector real: vacíos={empty}, con dedo={present}, capturas={captured}.");
                if (requireEmpty) Check(empty > 0 && present == 0 && captured == 0,
                    "La prueba de lector vacío detectó contacto: es necesario revisar el sensor antes de habilitar la asistencia.");
                return 0;
            }
            var gate = new FingerCaptureGate();
            Check(!gate.Observe(true, 0, true), "Abrir la pantalla no debe capturar aunque el detector arranque activo.");
            Check(!gate.Observe(true, 100, true), "Debe esperar primero una retirada real, sin captura al arrancar.");
            Check(!gate.Observe(false, 200, true), "Un frame vacío nunca debe capturarse.");
            gate.Observe(false, 300, true);
            Check(!gate.Observe(true, 400, true), "Debe confirmar el nuevo contacto antes de capturar.");
            Check(gate.Observe(true, 500, true), "Un contacto estable después de retirar el dedo debe capturarse.");
            Check(!gate.Observe(true, 600, true), "Mantener el dedo no debe repetir la lectura.");
            gate.Observe(false, 650, true);
            Check(!gate.Observe(true, 680, true), "Una interrupción breve no debe duplicar la captura.");
            Check(!gate.Observe(true, 780, true), "El contacto original continúa bloqueado hasta una retirada real.");
            gate.Observe(false, 900, true);
            Check(!gate.Observe(true, 1000, true), "Confirma el segundo contacto.");
            Check(gate.Observe(true, 1100, true), "El segundo contacto debe iniciar otra búsqueda sin cambiar de pestaña.");
            gate.Observe(false, 1200, false); gate.Observe(false, 1300, false);
            Check(!gate.Observe(true, 1400, false), "No se debe capturar en atención manual.");
            Check(gate.Observe(true, 1500, true), "Debe aceptar el contacto pendiente al salir de atención manual.");
            Console.WriteLine("Lectura continua: contacto, retirada estable, ocupación y repetición OK.");

            var p = new ExamDayView.ProcessItem(37, "37", "Proceso de admisión 2026");
            Check(p.ToString() == p.Nombre, "El selector debe mostrar solo el nombre del proceso.");
            var process = new ActiveProcess(5, "37", "Proceso de admisión 2026");
            Check(process.Id == 5 && process.AdmissionId == 37,
                "El proceso global debe distinguir el ID local del código de Admisión.");

            var app = new App(); app.InitializeComponent();
            var main = new MainWindow();
            var globalProcess = (ComboBox)main.FindName("GlobalProcess");
            var processes = new[] { process, new ActiveProcess(6, "38", "Otro proceso") };
            globalProcess.ItemsSource = processes;
            globalProcess.SelectedIndex = 0;
            Check(ActiveProcess.Required.Id == 5, "La barra lateral debe establecer el proceso global.");
            typeof(MainWindow).GetMethod("NavigateTo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, new object[] { "exam" });
            var tabs = (TabControl)main.FindName("WorkspaceTabs");
            Check(tabs.Items.Count == 2, "Los módulos deben compartir el mismo contexto.");
            var oldExamTab = tabs.SelectedItem;
            globalProcess.SelectedIndex = 1;
            Check(ActiveProcess.Required.Id == 6 && tabs.Items.Count == 1 && !ReferenceEquals(oldExamTab, tabs.SelectedItem),
                "Cambiar de proceso debe descartar el espacio de trabajo anterior.");
            main.Close();
            using var scanner = new ScannerService();
            using var backend = new BackendService();
            foreach (var role in new[] { 1, 2 })
            {
                App.UserRol = role;
                var view = new ExamDayView(scanner, backend);
                view.Measure(new Size(1100, double.PositiveInfinity));
                view.Arrange(new Rect(0, 0, 1100, 1000));
                var tab = (TabItem)view.FindName("DistributionTab");
                Check((tab.Visibility == Visibility.Visible) == (role == 1), "Permiso de importación incorrecto.");
                Check(view.FindName("DoorDni") is TextBox { Text: "", MaxLength: 8 },
                    "El ingreso por puerta debe iniciar sin DNI y admitir ocho dígitos.");
                Check(!((Button)view.FindName("ManualAttendance")).IsEnabled, "Confirmación manual sin captura.");
                Check(view.FindName("Scan") == null, "No debe requerirse un botón de captura.");
                Check((WrapPanel)view.FindName("ManualFingerPanel") is { Visibility: Visibility.Collapsed },
                    "La captura normal no debe mostrar selectores de mano o dedo.");
                var combo = (ComboBox)view.FindName("Processes");
                combo.ItemsSource = new[] { p }; combo.SelectedIndex = 0;
                Check(combo.SelectedItem.ToString() == p.Nombre, "Nombre del proceso incorrecto.");
                var photoCancellation = new CancellationTokenSource();
                var photoToken = photoCancellation.Token;
                typeof(ExamDayView).GetField("_profileCts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, photoCancellation);
                using var person = JsonDocument.Parse("{\"nombres\":\"Postulante nuevo\",\"dni\":\"01234567\",\"foto_b64\":null}");
                var showPerson = typeof(ExamDayView).GetMethod("ShowPerson", BindingFlags.Instance | BindingFlags.NonPublic)!;
                ((Task)showPerson.Invoke(view, new object[] { person.RootElement, false })!).GetAwaiter().GetResult();
                Check(photoToken.IsCancellationRequested, "Cambiar de persona debe cancelar la foto anterior.");
                var showResult = typeof(ExamDayView).GetMethod("ShowResult", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var review = typeof(ExamDayView).GetField("_reviewPending", BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (var state in new[] { "sin_coincidencia", "discrepancia_historica", "verificado" })
                {
                    using var result = JsonDocument.Parse("{\"control_id\":\"test\",\"mano\":\"derecha\",\"dedo\":\"indice\",\"estado\":\"" + state + "\",\"referencias\":{}}");
                    ((Task)showResult.Invoke(view, new object[] { result.RootElement, false, true })!).GetAwaiter().GetResult();
                    Check(!(bool)review.GetValue(view)!, "Un resultado automático no debe impedir la siguiente búsqueda: " + state);
                }
                using var manual = JsonDocument.Parse("{\"control_id\":\"test\",\"estado\":\"validacion_manual_pendiente\",\"referencias\":{}}");
                ((Task)showResult.Invoke(view, new object[] { manual.RootElement, true, false })!).GetAwaiter().GetResult();
                Check((bool)review.GetValue(view)!, "La atención manual explícita debe proteger la captura mientras se confirma.");
                typeof(ExamDayView).GetField("_loaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, true);
                var manualDni = (TextBox)view.FindName("ManualDni");
                manualDni.Text = "01234567";
                Check((bool)review.GetValue(view)!, "Escribir DNI debe proteger la atención manual.");
                manualDni.Text = "";
                Check(!(bool)review.GetValue(view)!, "Borrar DNI debe reanudar automáticamente la siguiente búsqueda.");
                Console.WriteLine("WPF: nombre, lectura automática y permisos OK, rol " + role);
            }
            Task.Run(ImportChecks.Run).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
