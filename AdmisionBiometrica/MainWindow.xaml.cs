using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AdmisionBiometrica;

public partial class MainWindow : Window
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;

    // Views
    private Views.RegistroView? _registroView;
    private Views.DashboardView? _dashboardView;
    private Views.EnrollView? _enrollView;
    private Views.IdentifyView? _identifyView;
    private Views.VerifyView? _verifyView;
    private Views.CompareImageView? _compareView;
    private Views.ImportView? _importView;
    private Views.PostulantesView? _postulantesView;
    private Views.ProcesosView? _procesosView;
    private Views.ObservadasView? _observadasView;
    private Views.AuditoriaView? _auditoriaView;
    private Views.ArchivosView? _archivosView;
    private Views.ConflictosView? _conflictosView;
    private Views.AdminConfigView? _adminView;
    private Views.ExamDayView? _examView;
    private Views.ExamTransferView? _examTransfer;

    // Current nav button
    private Button? _activeNav;
    private readonly Dictionary<string, TabItem> _openTabs = new();
    private bool _syncingNav;

    private bool _isDarkTheme = false;
    private bool _loadingProcesses;

    private async Task LoadGlobalProcesses()
    {
        if (_loadingProcesses) return;
        _loadingProcesses = true;
        GlobalProcess.IsEnabled = RefreshGlobalProcess.IsEnabled = false;
        GlobalProcessStatus.Text = "Cargando procesos...";
        var previous = ActiveProcess.Current;
        try
        {
            if (App.OfflineExamMode)
            {
                var offline = ActiveProcess.Required;
                GlobalProcess.ItemsSource = new[] { offline };
                GlobalProcess.SelectedItem = offline;
                GlobalProcessStatus.Text = "Paquete de examen local · sin conexión";
                return;
            }
            var items = await ActiveProcess.LoadAsync(_backend);
            GlobalProcess.ItemsSource = items;
            GlobalProcess.SelectedItem = items.FirstOrDefault(p => p.Id == previous?.Id) ?? items.FirstOrDefault();
            GlobalProcessStatus.Text = items.Count == 0 ? "No hay procesos activos. Sincronícelos en Procesos." : "";
        }
        catch (Exception ex) { GlobalProcessStatus.Text = ex.Message; }
        finally
        {
            _loadingProcesses = false;
            GlobalProcess.IsEnabled = RefreshGlobalProcess.IsEnabled = !App.OfflineExamMode;
        }
        ApplyGlobalProcess();
    }

    private async void ReloadGlobalProcesses(object sender, RoutedEventArgs e) => await LoadGlobalProcesses();

    private void GlobalProcessChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingProcesses) ApplyGlobalProcess();
    }

    private void ApplyGlobalProcess()
    {
        var selected = GlobalProcess.SelectedItem as ActiveProcess;
        if (ActiveProcess.Current == selected && WorkspaceTabs.Items.Count > 0) return;
        string destination = App.OfflineExamMode ? "exam"
            : (WorkspaceTabs.SelectedItem as TabItem)?.Tag as string ?? "dashboard";
        ActiveProcess.Current = selected;
        // Recreate each workspace so captures and pending imports cannot cross processes.
        WorkspaceTabs.Items.Clear();
        _openTabs.Clear();
        _registroView = null; _dashboardView = null; _enrollView = null;
        _identifyView = null; _verifyView = null; _compareView = null;
        _importView = null; _postulantesView = null; _procesosView = null;
        _observadasView = null; _auditoriaView = null; _archivosView = null;
        _conflictosView = null; _adminView = null; _examView = null; _examTransfer = null;
        if (selected != null) NavigateTo(destination);
    }

    public MainWindow()
    {
        InitializeComponent();
        _scanner = new ScannerService();
        _backend = new BackendService();

        // Pasar token de autenticación al backend
        if (!string.IsNullOrEmpty(App.AuthToken))
        {
            _backend.SetAuthToken(App.AuthToken);
        }

        // Mostrar nombre del usuario autenticado
        if (!string.IsNullOrEmpty(App.UserName) && UserInfoPanel != null)
        {
            foreach (var child in UserInfoPanel.Children)
            {
                if (child is TextBlock tb && tb.FontSize == 13)
                {
                    tb.Text = App.UserName;
                    break;
                }
            }
        }

        // Admin: Procesos, Importar, Observadas, Logs, Archivos, Conflictos y Admin solo para id_rol 1
        if (App.OfflineExamMode)
        {
            foreach (var item in new[] { NavDashboard, NavRegistro, NavEnroll, NavIdentify, NavVerify,
                         NavCompare, NavImport, NavPostulantes, NavProcesos, NavObservadas, NavAuditoria,
                         NavArchivos, NavConflictos, NavAdmin, NavPreparacion })
                item.Visibility = Visibility.Collapsed;
            NavExam.Visibility = Visibility.Visible;
            NavPreparacionLocal.Visibility = App.UserRol == 1 ? Visibility.Visible : Visibility.Collapsed;
            NavRedLocal.Visibility = Visibility.Visible;
            GlobalProcess.IsEnabled = false;
            RefreshGlobalProcess.Visibility = Visibility.Collapsed;
        }
        else if (App.UserRol == 1)
        {
            NavAdmin.Visibility = Visibility.Visible;
            NavPreparacion.Visibility = Visibility.Visible;
            NavProcesos.Visibility = Visibility.Visible;
            NavImport.Visibility = Visibility.Visible;
            NavObservadas.Visibility = Visibility.Visible;
            NavAuditoria.Visibility = Visibility.Visible;
            NavArchivos.Visibility = Visibility.Visible;
            NavConflictos.Visibility = Visibility.Visible;
        }
        else
        {
            NavProcesos.Visibility = Visibility.Collapsed;
            NavImport.Visibility = Visibility.Collapsed;
            NavObservadas.Visibility = Visibility.Collapsed;
            NavAuditoria.Visibility = Visibility.Collapsed;
            NavArchivos.Visibility = Visibility.Collapsed;
            NavConflictos.Visibility = Visibility.Collapsed;
        }

        _activeNav = NavDashboard;
        Loaded += async (_, _) => await LoadGlobalProcesses();

        Closing += (_, _) =>
        {
            _scanner.Dispose();
            _backend.Dispose();
        };
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        var dicts = Application.Current.Resources.MergedDictionaries;
        var themeDict = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("Theme.xaml") == true);

        if (_isDarkTheme)
        {
            // Cambiar a claro
            var darkDict = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("ColorsDark.xaml") == true);
            if (darkDict != null) dicts.Remove(darkDict);
            dicts.Insert(0, new ResourceDictionary { Source = new Uri("Themes/ColorsLight.xaml", UriKind.Relative) });
            BtnTheme.Content = "\uE708";
            _isDarkTheme = false;
        }
        else
        {
            // Cambiar a oscuro
            var lightDict = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("ColorsLight.xaml") == true);
            if (lightDict != null) dicts.Remove(lightDict);
            dicts.Insert(0, new ResourceDictionary { Source = new Uri("Themes/ColorsDark.xaml", UriKind.Relative) });
            BtnTheme.Content = "\uE706";
            _isDarkTheme = true;
        }

        // Mantener Theme.xaml al final
        if (themeDict != null)
        {
            dicts.Remove(themeDict);
            dicts.Add(themeDict);
        }
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            // Reset all
            NavDashboard.Style = (Style)FindResource("SidebarItem");
            NavRegistro.Style = (Style)FindResource("SidebarItem");
            NavEnroll.Style = (Style)FindResource("SidebarItem");
            NavIdentify.Style = (Style)FindResource("SidebarItem");
            NavVerify.Style = (Style)FindResource("SidebarItem");
            NavCompare.Style = (Style)FindResource("SidebarItem");
            NavImport.Style = (Style)FindResource("SidebarItem");
            NavPostulantes.Style = (Style)FindResource("SidebarItem");
            NavProcesos.Style = (Style)FindResource("SidebarItem");
            NavObservadas.Style = (Style)FindResource("SidebarItem");
            NavAuditoria.Style = (Style)FindResource("SidebarItem");
            NavArchivos.Style = (Style)FindResource("SidebarItem");
            NavConflictos.Style = (Style)FindResource("SidebarItem");
            NavAdmin.Style = (Style)FindResource("SidebarItem");
            NavExam.Style = (Style)FindResource("SidebarItem");
            NavPreparacionLocal.Style = (Style)FindResource("SidebarItem");
            NavRedLocal.Style = (Style)FindResource("SidebarItem");

            btn.Style = (Style)FindResource("SidebarItemActive");
            _activeNav = btn;

            var name = btn.Name.Replace("Nav", "").ToLower();
            NavigateTo(name);
        }
    }

    private void NavigateTo(string view)
    {
        if (App.OfflineExamMode && view is not ("exam" or "preparacionlocal" or "redlocal"))
        {
            GlobalProcessStatus.Text = "El paquete sin conexión está habilitado para el panel Examen.";
            return;
        }
        if (!App.OfflineExamMode && view == "redlocal") return;
        if (view == "preparacionlocal" && (!App.OfflineExamMode || App.UserRol != 1))
        {
            MessageBox.Show("La preparación local está disponible solo para el administrador del paquete sin red.",
                "Acceso denegado", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ActiveProcess.Current == null && view is not ("procesos" or "admin"))
        {
            GlobalProcessStatus.Text = "Seleccione un proceso para comenzar.";
            return;
        }
        // Vistas solo para administradores (id_rol 1)
        if ((view == "admin" || view == "procesos" || view == "import" || view == "observadas" || view == "auditoria" || view == "archivos" || view == "conflictos" || view == "preparacion") && App.UserRol != 1)
        {
            MessageBox.Show("Acceso denegado: solo administradores (id_rol 1)", "Acceso denegado", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (_activeNav != null) _activeNav.Style = (Style)FindResource("SidebarItemActive");
            return;
        }

        if (_openTabs.TryGetValue(view, out var existing))
        {
            WorkspaceTabs.SelectedItem = existing;
            return;
        }

        var content = CreateView(view);
        var tab = new TabItem
        {
            Tag = view,
            Content = content,
            Header = CreateTabHeader(view, TitleFor(view))
        };
        _openTabs[view] = tab;
        WorkspaceTabs.Items.Add(tab);
        WorkspaceTabs.SelectedItem = tab;
    }

    private object CreateView(string view) => view switch
    {
        "dashboard" => _dashboardView ??= new Views.DashboardView(_backend),
        "registro" => _registroView ??= new Views.RegistroView(_scanner, _backend),
        "enroll" => _enrollView ??= new Views.EnrollView(_scanner, _backend),
        "identify" => _identifyView ??= new Views.IdentifyView(_scanner, _backend),
        "verify" => _verifyView ??= new Views.VerifyView(_scanner, _backend),
        "compare" => _compareView ??= new Views.CompareImageView(_scanner, _backend),
        "import" => _importView ??= new Views.ImportView(_backend),
        "postulantes" => _postulantesView ??= new Views.PostulantesView(_backend),
        "procesos" => _procesosView ??= new Views.ProcesosView(_backend),
        "observadas" => _observadasView ??= new Views.ObservadasView(_backend),
        "auditoria" => _auditoriaView ??= new Views.AuditoriaView(_backend),
        "archivos" => _archivosView ??= new Views.ArchivosView(_backend),
        "conflictos" => _conflictosView ??= new Views.ConflictosView(_backend),
        "admin" => _adminView ??= new Views.AdminConfigView(_backend),
        "exam" => _examView ??= new Views.ExamDayView(_scanner, _backend),
        "preparacionlocal" => new Views.OfflinePreparationView(),
        "redlocal" => new Views.LocalLanView(),
        "preparacion" => _examTransfer ??= new Views.ExamTransferView(_backend),
        _ => _dashboardView ??= new Views.DashboardView(_backend),
    };

    private static string TitleFor(string view) => view switch
    {
        "dashboard" => "Panel general",
        "registro" => "Registro",
        "postulantes" => "Postulantes",
        "enroll" => "Enrolar",
        "identify" => "Identificar 1:N",
        "verify" => "Verificar 1:1",
        "compare" => "Comparar",
        "import" => "Importar",
        "procesos" => "Procesos",
        "observadas" => "Observadas",
        "auditoria" => "Logs",
        "archivos" => "Archivos",
        "conflictos" => "Conflictos",
        "admin" => "Admin",
        "exam" => "Examen",
        "preparacionlocal" => "Preparación local",
        "redlocal" => "Red local",
        "preparacion" => "Preparación de examen",
        _ => view
    };

    private object CreateTabHeader(string view, string title)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var titleTb = new TextBlock
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        panel.Children.Add(titleTb);
        var close = new Button
        {
            Content = "✕",
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            FontSize = 10,
            Cursor = Cursors.Hand,
            ToolTip = "Cerrar pestaña",
            Tag = view
        };
        close.Style = (Style)FindResource("BtnIcon");
        close.Click += CloseTab_Click;
        panel.Children.Add(close);
        return panel;
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || btn.Tag is not string view) return;
        if (!_openTabs.TryGetValue(view, out var tab)) return;
        if (tab.Content is IDisposable disposable)
        {
            disposable.Dispose();
            if (disposable is Views.LocalLanView localLan) App.UnregisterLocalLanService(localLan);
        }
        WorkspaceTabs.Items.Remove(tab);
        _openTabs.Remove(view);
        if (WorkspaceTabs.Items.Count == 0)
            NavigateTo("dashboard");
    }

    private void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNav) return;
        if (WorkspaceTabs.SelectedItem is not TabItem tab || tab.Tag is not string view) return;
        _syncingNav = true;
        try
        {
            HighlightNav(view);
        }
        finally { _syncingNav = false; }
    }

    private void HighlightNav(string view)
    {
        NavDashboard.Style = (Style)FindResource("SidebarItem");
        NavRegistro.Style = (Style)FindResource("SidebarItem");
        NavEnroll.Style = (Style)FindResource("SidebarItem");
        NavIdentify.Style = (Style)FindResource("SidebarItem");
        NavVerify.Style = (Style)FindResource("SidebarItem");
        NavCompare.Style = (Style)FindResource("SidebarItem");
        NavImport.Style = (Style)FindResource("SidebarItem");
        NavPostulantes.Style = (Style)FindResource("SidebarItem");
        NavProcesos.Style = (Style)FindResource("SidebarItem");
        NavObservadas.Style = (Style)FindResource("SidebarItem");
        NavAuditoria.Style = (Style)FindResource("SidebarItem");
        NavArchivos.Style = (Style)FindResource("SidebarItem");
        NavConflictos.Style = (Style)FindResource("SidebarItem");
        NavAdmin.Style = (Style)FindResource("SidebarItem");
        NavPreparacion.Style = (Style)FindResource("SidebarItem");
            NavExam.Style = (Style)FindResource("SidebarItem");

        Button? nav = view switch
        {
            "dashboard" => NavDashboard,
            "registro" => NavRegistro,
            "enroll" => NavEnroll,
            "identify" => NavIdentify,
            "verify" => NavVerify,
            "compare" => NavCompare,
            "import" => NavImport,
            "postulantes" => NavPostulantes,
            "procesos" => NavProcesos,
            "observadas" => NavObservadas,
            "auditoria" => NavAuditoria,
            "archivos" => NavArchivos,
            "conflictos" => NavConflictos,
            "admin" => NavAdmin,
            "exam" => NavExam,
            "preparacion" => NavPreparacion,
            _ => null
        };
        if (nav != null)
        {
            nav.Style = (Style)FindResource("SidebarItemActive");
            _activeNav = nav;
        }
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (SidebarColumn.Width.Value > 100)
        {
            SidebarColumn.Width = new GridLength(64);
            InstitutionBrand.Visibility = Visibility.Collapsed;
            MenuLabel.Visibility = Visibility.Collapsed;
            UserProfilePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarColumn.Width = new GridLength(252);
            InstitutionBrand.Visibility = Visibility.Visible;
            MenuLabel.Visibility = Visibility.Visible;
            UserProfilePanel.Visibility = Visibility.Visible;
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
        base.OnMouseDown(e);
    }
}
