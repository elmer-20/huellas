using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;

public partial class DashboardView : UserControl
{
    private readonly BackendService _backend;

    public sealed record CapturaDiaria(string Dia, int Total, double Altura, string Detalle);
    public sealed record HuellaReciente(string Persona, string Detalle, string Fecha);
    public sealed record GrupoHuellas(string Nombre, string Total, double Porcentaje);

    public DashboardView(BackendService backend)
    {
        _backend = backend;
        InitializeComponent();
        Loaded += async (_, _) => await CargarAsync();
    }

    private async void Actualizar_Click(object sender, RoutedEventArgs e) => await CargarAsync();

    private async Task CargarAsync()
    {
        if (!Actualizar.IsEnabled || ActiveProcess.Current is not { } proceso) return;
        Actualizar.IsEnabled = false;
        Proceso.Text = proceso.Name;
        EstadoPanel.Text = "Cargando datos…";

        try
        {
            var postulantes = LeerJsonAsync(() => _backend.GetPostulantesPorProcesoAsync(proceso.Id, 1, 0));
            var huellas = LeerJsonAsync(() => _backend.GetHuellasAsync(4));
            var observadas = LeerJsonAsync(() => _backend.GetHuellasObservadasAsync(1));
            var inscritos = IntentarAsync(() => _backend.GetInscripcionesAsync(proceso.Id));
            var asistencias = IntentarAsync(async () =>
                (JsonElement?)await _backend.ExamGetAsync($"{proceso.Id}/attendance-counts"));
            var locales = IntentarAsync(async () =>
                ((int postulantes, int huellas, int pendientes)?)await App.Sqlite.GetLocalStatsAsync(proceso.Id));
            var capturas = IntentarAsync(() => App.Sqlite.QueryCountsAsync($"""
                SELECT date(created_at,'localtime'), COUNT(*)
                FROM huellas WHERE tenant_key=$tk AND proceso_id={proceso.Id}
                  AND deleted_at IS NULL AND date(created_at,'localtime') BETWEEN date('now','localtime','-6 days') AND date('now','localtime')
                GROUP BY 1
                """));
            var manos = IntentarAsync(() => App.Sqlite.QueryCountsAsync($"""
                SELECT COALESCE(NULLIF(mano,''),'Sin indicar'), COUNT(*)
                FROM huellas WHERE tenant_key=$tk AND proceso_id={proceso.Id} AND deleted_at IS NULL
                GROUP BY 1 ORDER BY 2 DESC
                """));
            var etapas = IntentarAsync(() => App.Sqlite.QueryCountsAsync($"""
                SELECT COALESCE(NULLIF(etapa,''),'Sin indicar'), COUNT(*)
                FROM huellas WHERE tenant_key=$tk AND proceso_id={proceso.Id} AND deleted_at IS NULL
                GROUP BY 1 ORDER BY 2 DESC
                """));

            await Task.WhenAll(postulantes, huellas, observadas, inscritos, asistencias, locales, capturas, manos, etapas);
            if (ActiveProcess.Current?.Id != proceso.Id) return;

            var local = await locales;
            var datosHuellas = await huellas;
            var totalPostulantes = Numero(await postulantes, "total");
            var totalHuellas = Numero(datosHuellas, "total");
            Postulantes.Text = Formato(totalPostulantes ?? local?.postulantes);
            FuentePostulantes.Text = totalPostulantes.HasValue ? "En el servidor" : "En este equipo";
            Huellas.Text = Formato(totalHuellas ?? local?.huellas);
            FuenteHuellas.Text = totalHuellas.HasValue ? "En el servidor" : "En este equipo";
            Observadas.Text = Formato(Numero(await observadas, "total"));
            Pendientes.Text = Formato(local?.pendientes);

            var datosInscritos = await inscritos;
            MostrarAdmision(datosInscritos);
            MostrarCapturas(await capturas);
            MostrarDistribucion(await manos, await etapas);
            MostrarRecientes(datosHuellas);
            var datosAsistencia = await asistencias;
            Puerta.Text = Formato(Numero(datosAsistencia, "puerta"));
            Biometria.Text = Formato(Numero(datosAsistencia, "biometrica"));
            EstadoPanel.Text = totalPostulantes is null && totalHuellas is null ? "Servidor no disponible"
                : datosInscritos is null || datosAsistencia is null ? "Algunos datos no están disponibles"
                : $"Actualizado a las {DateTime.Now:HH:mm}";
        }
        finally
        {
            Actualizar.IsEnabled = true;
        }
    }

    private void MostrarAdmision(Dictionary<string, DatosInscripcion>? estados)
    {
        int confirmados = estados?.Values.Count(estado => estado.Confirmada) ?? 0;
        Inscritos.Text = estados is null ? "—" : Formato(confirmados);
        var porcentaje = estados is { Count: > 0 } ? (double)confirmados / estados.Count : 0;
        AvanceInscritos.Value = porcentaje * 100;
        Cobertura.Text = estados is { Count: > 0 } ? porcentaje.ToString("P0") : "—";
        ResumenAdmision.Text = estados switch
        {
            null => "Padrón no disponible",
            { Count: 0 } => "Aún no hay DNI consultados",
            _ => $"{confirmados:N0} de {estados.Count:N0} DNI consultados"
        };
    }

    private void MostrarCapturas(List<(string key, int count)>? datos)
    {
        if (datos is null)
        {
            Capturas.ItemsSource = null;
            ResumenCapturas.Text = "Historial local no disponible";
            return;
        }

        var porDia = datos.ToDictionary(dato => dato.key, dato => dato.count);
        int escala = Math.Max(1, datos.Select(dato => dato.count).DefaultIfEmpty().Max());
        var hoy = DateTime.Today;
        Capturas.ItemsSource = Enumerable.Range(0, 7).Select(i =>
        {
            var fecha = hoy.AddDays(i - 6);
            int total = porDia.GetValueOrDefault(fecha.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            return new CapturaDiaria(fecha.ToString("dd/MM"), total, Math.Max(2, 92d * total / escala),
                $"{fecha:D} · {total:N0} huellas");
        }).ToArray();
        ResumenCapturas.Text = $"{datos.Sum(dato => dato.count):N0} huellas en este equipo";
    }

    private void MostrarRecientes(JsonElement? datos)
    {
        var recientes = datos is { ValueKind: JsonValueKind.Object } json &&
            json.TryGetProperty("data", out var registros) && registros.ValueKind == JsonValueKind.Array
            ? registros.EnumerateArray().Where(fila => fila.ValueKind == JsonValueKind.Object).Select(fila =>
        {
            string nombre = $"{Texto(fila, "nombres")} {Texto(fila, "apellidos")}".Trim();
            string detalle = string.Join(" · ", new[] { Texto(fila, "etapa"), Texto(fila, "mano"), Texto(fila, "dedo") }
                .Where(valor => !string.IsNullOrWhiteSpace(valor)));
            var fecha = DateTimeOffset.TryParse(Texto(fila, "fecha_creacion"), out var momento)
                ? momento.ToLocalTime().ToString("dd/MM HH:mm") : "";
            return new HuellaReciente(nombre.Length > 0 ? nombre : $"DNI {Texto(fila, "documento")}", detalle, fecha);
        }).ToArray() : null;
        Recientes.ItemsSource = recientes;
        EstadoRecientes.Text = recientes is null ? "Datos del servidor no disponibles"
            : recientes is { Length: 0 } ? "Aún no hay huellas registradas en este proceso." : "";
        EstadoRecientes.Visibility = EstadoRecientes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MostrarDistribucion(List<(string key, int count)>? manos, List<(string key, int count)>? etapas)
    {
        var hayDatos = manos is { Count: > 0 } && etapas is { Count: > 0 };
        Distribucion.Visibility = hayDatos ? Visibility.Visible : Visibility.Collapsed;
        EstadoDistribucion.Visibility = hayDatos ? Visibility.Collapsed : Visibility.Visible;
        EstadoDistribucion.Text = manos is null || etapas is null ? "Distribución local no disponible."
            : "Aún no hay huellas del proceso en este equipo.";
        var total = Math.Max(1, manos?.Sum(item => item.count) ?? 0);
        Manos.ItemsSource = manos?.Select(Grupo).ToArray();
        Etapas.ItemsSource = etapas?.Select(Grupo).ToArray();
        GrupoHuellas Grupo((string key, int count) dato) =>
            new(dato.key, Formato(dato.count), 100d * dato.count / total);
    }

    private static string Formato(int? valor) => valor?.ToString("N0") ?? "—";

    private static int? Numero(JsonElement? datos, string propiedad) =>
        datos is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(propiedad, out var valor) &&
        valor.ValueKind == JsonValueKind.Number && valor.TryGetInt32(out var numero)
            ? numero : null;

    private static string Texto(JsonElement json, string propiedad) =>
        json.TryGetProperty(propiedad, out var valor) && valor.ValueKind == JsonValueKind.String
            ? valor.GetString() ?? "" : "";

    private static Task<JsonElement?> LeerJsonAsync(Func<Task<string>> consulta) => IntentarAsync(async () =>
    {
        using var json = JsonDocument.Parse(await consulta());
        return (JsonElement?)json.RootElement.Clone();
    });

    private static async Task<T?> IntentarAsync<T>(Func<Task<T>> consulta)
    {
        try { return await consulta(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            return default;
        }
    }

    private void Registro_Click(object sender, RoutedEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.NavRegistro.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private void Postulantes_Click(object sender, RoutedEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.NavPostulantes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private void Examen_Click(object sender, RoutedEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.NavExam.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
