using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using AIControlTower.Models;
using AIControlTower.Services;
using AIControlTower.ViewModels;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AIControlTower;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly InstallationService _installationService = new();
    private JevControlWindow? _jevWindow;
    private NoticeReceiptsWindow? _receiptWindow;
    private readonly PcJobsPanel _pcJobsPanel;
    private ListBox? _activeProgramList;
    private Task? _initializeTask;
    private double _catalogOffset;
    private readonly Dictionary<string, bool> _expandedFunctions = new();
    private bool _paneWidthsInitialized,_restoringReaderOrigin;
    private double _expandedLogHeight=140;
    private ReaderOrigin? _readerOrigin;
    private SystemTrayService? _tray;
    private bool _trayExitRequested,_sessionEnding;
    private DateTimeOffset _lastRuntimeStatus;
    private sealed record ReaderOrigin(TabItem Tab,WorkspaceReaderSelection Selection,
        (ScrollViewer View,double Vertical,double Horizontal)[] Scrolls,(Expander View,bool Expanded)[] Groups);

    public MainWindow(ControlTowerSettings? settings = null) : this(settings,null) { }
    public MainWindow(ControlTowerSettings? settings, StartupPolicy? startupPolicy)
    {
        _viewModel = new(settings,true,JobManager.RecoverInterruptedRuns,startupPolicy,null);
        ThemeService.Apply(_viewModel.DarkMode);
        InitializeComponent();
        DataContext = _viewModel;
        if(_viewModel.IsManualControl)Title=$"통합 관제탑 · {_viewModel.ApplicationVersionLabel}";
        else if(_viewModel.IsReadOnlyView)Title=$"통합 관제탑 · {_viewModel.ApplicationVersionLabel} · 로컬 조회 (외부 실행/공유 보류)";
        _viewModel.Documents.Opened+=(_,_)=>WorkspaceTabs.SelectedItem=DocumentReaderTab;
        _viewModel.Documents.Opening+=(_,_)=>CaptureReaderOrigin();
        _viewModel.Documents.ReturnRequested+=(_,_)=>RestoreReaderOrigin();
        _pcJobsPanel = new PcJobsPanel(_viewModel.PcConnection,_viewModel);
        if(_viewModel.IsManualControl)_viewModel.PcConnection.PropertyChanged+=(_,e)=>SaveManualRuntimeStatus(force:e.PropertyName==nameof(PcConnectionViewModel.Diagnostics));
        PcJobsHost.Content = _pcJobsPanel;
        PreviewMouseWheel += MouseWheelRouting.HandlePreviewMouseWheel;
        SourceInitialized += (_, _) => ApplyTitlebarTheme();
        Loaded += async (_, _) => { EnsureSelectedTabVisible(WorkspaceTabs);StartOwnedTray();await InitializeAsync(); };
        SizeChanged += (_, _) => { ApplyResponsiveLayout();Dispatcher.BeginInvoke(()=>EnsureSelectedTabVisible(WorkspaceTabs),System.Windows.Threading.DispatcherPriority.Loaded); };
        _viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedProgram)) { ApplyResponsiveLayout(); Dispatcher.BeginInvoke(SynchronizeProgramSelections, System.Windows.Threading.DispatcherPriority.DataBind); } };
        _viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.DarkMode)) ApplyTitlebarTheme(); };
        _viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedProject)) { UpdateProjectShortcuts(); QuickEntryNotice.Text = "선택 후 아래 버튼으로 결과·자료를 엽니다."; } };
        UpdateProjectShortcuts();
        _viewModel.CatalogRefreshing += (_, _) => CaptureCatalogView();
        _viewModel.CatalogRefreshed += (_, _) => Dispatcher.BeginInvoke(RestoreCatalogView, System.Windows.Threading.DispatcherPriority.Loaded);
        Closing += HandleWindowClosing;
        Closed += (_, _) => { _tray?.Dispose();_viewModel.Dispose(); };
    }
    private void StartOwnedTray()
    {
        if(!_viewModel.IsManualControl || _tray is not null)return;
        _tray=new SystemTrayService();
        _tray.AvailabilityChanged+=(_,_)=>{if(!_tray.IsAvailable&&!IsVisible&&!_sessionEnding)Show();SaveManualRuntimeStatus();};
        _tray.TryStart(()=>{Show();if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;Activate();},RequestTrayExit);
        SaveManualRuntimeStatus();
    }
    private void SaveManualRuntimeStatus(bool force=false)
    {
        if(!_viewModel.IsManualControl || _sessionEnding)return;
        var now=DateTimeOffset.UtcNow;if(!force&&now-_lastRuntimeStatus<TimeSpan.FromSeconds(1))return;
        try
        {
            const string root=@"D:\A_KJ\AI\ControlTowerData\manual-control";
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root,"manual-control-status.json"),System.Text.Json.JsonSerializer.Serialize(new
            { schemaVersion=1,mode="manual-control",processId=Environment.ProcessId,version=typeof(MainWindow).Assembly.GetName().Version?.ToString(),
              updatedAt=now,trayRegistered=_tray?.IsAvailable==true,pcConnected=_viewModel.PcConnection.IsConnected,
              autoReconnectSuppressed=_viewModel.PcConnection.AutoReconnectSuppressed,ownedJobsBusy=_viewModel.IsBusy,
              pcStatus=_viewModel.PcConnection.Diagnostics }));
            _lastRuntimeStatus=now;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
    }
    public void PrepareSessionEnding() => _sessionEnding=true;
    public Task<string> RequestOwnedManualExitAsync() => _viewModel.RequestManualExitAsync(_initializeTask ?? Task.CompletedTask);
    public void CompleteOwnedManualExit()
    {
        // Only invoked after the authenticated response is flushed and actual work is drained.
        if(!_viewModel.IsManualControl || !_viewModel.ManualExitFrozen)return;
        _trayExitRequested=true;
        Application.Current.Shutdown();
    }
    private void HandleWindowClosing(object? sender,System.ComponentModel.CancelEventArgs e)
    {
        if(!_viewModel.IsManualControl)return;
        var decision=BackgroundLifetimePolicy.EvaluateClose(_tray?.IsAvailable==true,_trayExitRequested,_viewModel.IsBusy,_sessionEnding);
        if(decision==WindowCloseAction.Exit)return;
        e.Cancel=true;
        if(decision==WindowCloseAction.HideToTray)Hide();
        else { _trayExitRequested=false;if(!IsVisible)Show(); }
    }
    private async void RequestTrayExit()
    {
        if(await RequestOwnedManualExitAsync()=="accepted")CompleteOwnedManualExit();
        else {_trayExitRequested=false;Show();}
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
    private void ApplyTitlebarTheme()
    {
        var dark = _viewModel.DarkMode ? 1 : 0;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
    }
    private void Theme_Click(object sender, RoutedEventArgs e) => _viewModel.DarkMode = !_viewModel.DarkMode;
    private void LightTheme_Click(object sender,RoutedEventArgs e)=>_viewModel.DarkMode=false;
    private void DarkTheme_Click(object sender,RoutedEventArgs e)=>_viewModel.DarkMode=true;
    public static void EnsureSelectedTabVisible(TabControl tabs)
    {
        tabs.UpdateLayout();
        if(tabs.SelectedItem is not TabItem selected)return;
        var scroll=Descendants(tabs).OfType<ScrollViewer>().FirstOrDefault(s=>s.Name=="TabHeaderScroll");
        if(scroll is null)return;
        FrameworkElement viewport=Descendants(scroll).OfType<ScrollContentPresenter>().FirstOrDefault()??(FrameworkElement)scroll;
        if(viewport.ActualWidth<=0 || !viewport.IsAncestorOf(selected))return;
        selected.BringIntoView(new Rect(selected.RenderSize));
        var bounds=selected.TransformToAncestor(viewport).TransformBounds(new Rect(selected.RenderSize));
        var delta=bounds.Right>viewport.ActualWidth?bounds.Right-viewport.ActualWidth+2:bounds.Left<0?bounds.Left-2:0;
        if(delta!=0)scroll.ScrollToHorizontalOffset(Math.Max(0,scroll.HorizontalOffset+delta));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        yield return element;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            foreach (var child in Descendants(System.Windows.Media.VisualTreeHelper.GetChild(element,i))) yield return child;
    }
    private void CaptureCatalogView()
    {
        _catalogOffset = Descendants(ProjectList).OfType<ScrollViewer>().FirstOrDefault()?.VerticalOffset ?? 0;
        _expandedFunctions.Clear();
        foreach (var group in Descendants(WorkspaceContent).OfType<Expander>().Where(e => e.DataContext is FunctionItem))
            _expandedFunctions[((FunctionItem)group.DataContext).Id] = group.IsExpanded;
    }
    private void RestoreCatalogView()
    {
        foreach (var group in Descendants(WorkspaceContent).OfType<Expander>().Where(e => e.DataContext is FunctionItem))
            if (_expandedFunctions.TryGetValue(((FunctionItem)group.DataContext).Id, out var open)) group.SetCurrentValue(Expander.IsExpandedProperty,open);
        Descendants(ProjectList).OfType<ScrollViewer>().FirstOrDefault()?.ScrollToVerticalOffset(_catalogOffset);
    }

    public Task InitializeAsync() => _viewModel.ManualExitFrozen ? Task.CompletedTask : _initializeTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        ApplyResponsiveLayout();
        if (!SystemParameters.ClientAreaAnimation) _viewModel.ReduceMotion = true;
        FadeIn(WorkspaceContent);
        if(_viewModel.IsManualControl){ await _viewModel.InitializeManualAsync(); return; }
        await _viewModel.StartupMode.InitializeAsync(
            _viewModel.DiscoverAsync,
            async()=>{await _viewModel.RefreshAsync();await _viewModel.RefreshWorkDashboardAsync();await _viewModel.SyncCommunicationAsync(true);},
            InitializeOperationalAsync);
    }
    private void CaptureReaderOrigin()
    {
        if(_restoringReaderOrigin || WorkspaceTabs.SelectedItem is not TabItem tab || tab==DocumentReaderTab)return;
        var root=tab.Content as DependencyObject;
        var children=root is null?Array.Empty<DependencyObject>():Descendants(root).ToArray();
        _readerOrigin=new(tab,WorkspaceReaderSelection.Capture(_viewModel),
            children.OfType<ScrollViewer>().Select(s=>(s,s.VerticalOffset,s.HorizontalOffset)).ToArray(),
            children.OfType<Expander>().Select(e=>(e,e.IsExpanded)).ToArray());
        _viewModel.Documents.CanReturnToOrigin=true;
    }
    private void RestoreReaderOrigin()
    {
        if(_readerOrigin is not { } state)return;
        _restoringReaderOrigin=true;
        try
        {
            state.Selection.Restore(_viewModel);
            WorkspaceTabs.SelectedItem=state.Tab;
            Dispatcher.BeginInvoke(()=>
            {
                foreach(var group in state.Groups)group.View.SetCurrentValue(Expander.IsExpandedProperty,group.Expanded);
                foreach(var scroll in state.Scrolls){scroll.View.ScrollToVerticalOffset(scroll.Vertical);scroll.View.ScrollToHorizontalOffset(scroll.Horizontal);}
                SynchronizeProgramSelections();
            },System.Windows.Threading.DispatcherPriority.Loaded);
        }
        finally {_restoringReaderOrigin=false;}
    }
    private void Log_Expanded(object sender,RoutedEventArgs e)
    { if(JobLogRow is null)return;JobLogRow.MinHeight=65;JobLogRow.Height=new GridLength(_expandedLogHeight); }
    private void Log_Collapsed(object sender,RoutedEventArgs e)
    { if(JobLogRow is null)return;if(JobLogRow.Height.IsAbsolute)_expandedLogHeight=JobLogRow.Height.Value;JobLogRow.MinHeight=0;JobLogRow.Height=GridLength.Auto; }
    private async Task InitializeOperationalAsync()
    {
        await _viewModel.DiscoverAsync();
        await _viewModel.RefreshAsync();
        await _viewModel.RefreshWorkDashboardAsync();
        await _viewModel.RefreshRosterAsync(); await _viewModel.RefreshServerAsync(true);
        if (_viewModel.AutoCommunication) await _viewModel.SyncCommunicationAsync(true);
    }

    private void ApplyResponsiveLayout()
    {
        if (ContentShell is null) return;
        var compact = ActualHeight < 820;
        var narrow = ActualWidth < 1220;
        ContentShell.Margin = new Thickness(narrow ? 12 : 16);
        PageHeader.Margin = new Thickness(0, 0, 0, compact ? 8 : 14);
        WorkspaceContent.Margin = new Thickness(0, compact ? 16 : 20, 0, 0);
        if(!_paneWidthsInitialized)
        {
            CatalogColumn.Width = new GridLength(narrow ? 230 : 264);
            InspectorColumn.Width = new GridLength(narrow ? 246 : 284);
            _paneWidthsInitialized=true;
        }
        ProjectHeaderFace.Padding = new Thickness(compact || narrow ? 18 : 24);
        ProjectCategory.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ProjectHeaderBody.Margin = new Thickness(0);
        ProjectHeader.Margin = new Thickness(0, 0, 0, compact ? 12 : 16);
        ProjectTitle.FontSize = narrow ? 27 : 32;
        ProjectDescription.MaxHeight = compact ? 44 : 60;
        ProjectPathLine.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        LogPanel.Margin = new Thickness(0);
        var hideMetadata = compact && _viewModel.HasSelectedCommands;
        ProgramInspector.Padding = new Thickness(compact ? 14 : 20);
        InspectorType.Visibility = hideMetadata ? Visibility.Collapsed : Visibility.Visible;
        InspectorStatus.Visibility = hideMetadata ? Visibility.Collapsed : Visibility.Visible;
        InspectorActionLabel.Visibility = hideMetadata ? Visibility.Collapsed : Visibility.Visible;
        InspectorActions.Margin = new Thickness(0,compact ? 6 : 16,0,0);
        InspectorMetadata.Visibility = hideMetadata ? Visibility.Collapsed : Visibility.Visible;
        InspectorMetadataRow.Height = hideMetadata ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }

    private void FadeIn(UIElement element)
    {
        if (_viewModel.ReduceMotion || !SystemParameters.ClientAreaAnimation)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;
            element.RenderTransform = System.Windows.Media.Transform.Identity;
            return;
        }
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0.84, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
        var offset = new System.Windows.Media.TranslateTransform();
        element.RenderTransform = offset;
        offset.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void Projects_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != sender || e.AddedItems.Count == 0 || WorkspaceContent is null) return;
        if (e.AddedItems[0] is ProjectItem project) _viewModel.SelectedProject = project;
        _activeProgramList = null;
        FadeIn(ProjectHeader);
        FadeIn(ProgramInspector);
    }

    // Navigation only; uses the catalog's existing actions and never submits work here.
    private ProgramItem? ProjectShortcutTarget(string kind) => _viewModel.SelectedProject?.Functions
        .SelectMany(f => f.Programs).FirstOrDefault(p => kind == "review"
            ? p.Id.EndsWith("/review-current", StringComparison.Ordinal)
            : p.Id.EndsWith("/current-production", StringComparison.Ordinal) || p.Id.EndsWith("/outputs", StringComparison.Ordinal));
    private void UpdateProjectShortcuts()
    {
        ProjectResultShortcut.IsEnabled = ProjectShortcutTarget("result") is not null;
        ProjectReviewShortcut.IsEnabled = ProjectShortcutTarget("review") is not null;
        ProjectReviewShortcut.Content = ProjectReviewShortcut.IsEnabled ? "리뷰 선택" : "리뷰 미연결";
    }
    private void ProjectShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string kind } || _viewModel.SelectedProject is not { } project) return;
        if (kind == "attention")
        {
            var dashboard = _viewModel.SelectedProjectDashboard;
            dashboard.ProjectFilterId = _viewModel.SelectedProjectRecordId;
            dashboard.Search = "";
            dashboard.WorkerFilterKey = "";
            dashboard.StatusFilterKey = "needs-action";
            WorkspaceTabs.SelectedItem = ReferenceEquals(dashboard, _viewModel.ManagementDashboard) ? ManagementProcessTab : WorkDashboardTab;
            return;
        }
        if (kind == "recent") { ProjectContentTabs.SelectedItem = ProjectActivityTab; return; }
        if (ProjectShortcutTarget(kind) is not { } target) return;
        _viewModel.ProgramSearch = "";
        _viewModel.SelectedProgram = target;
        ProjectContentTabs.SelectedIndex = 0;
        void Expand(DependencyObject node)
        {
            if (node is Expander { DataContext: FunctionItem function } group && function.Programs.Any(p => p.Id == target.Id)) group.IsExpanded = true;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++) Expand(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        Dispatcher.BeginInvoke(() =>
        {
            Expand(ProjectContentTabs);
            ProjectContentTabs.UpdateLayout();
            var item = Descendants(ProjectContentTabs).OfType<ListBox>().Select(list => list.ItemContainerGenerator.ContainerFromItem(target)).OfType<FrameworkElement>().FirstOrDefault();
            if (item is not null && ProgramScroll.Content is UIElement content)
                ProgramScroll.ScrollToVerticalOffset(item.TranslatePoint(new Point(0, 0), content).Y);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        QuickEntryNotice.Text = "선택한 " + target.DisplayName + " · 아래 버튼으로 열기를 선택하세요.";
    }
    private void Programs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox list || e.AddedItems.Count == 0 || e.AddedItems[0] is not ProgramItem program) return;
        _activeProgramList = list;
        _viewModel.SelectedProgram = program;
        FadeIn(ProgramInspector);
        e.Handled = true;
    }
    private void SynchronizeProgramSelections()
    {
        void Visit(DependencyObject element)
        {
            if (element is ListBox list && list.Items.OfType<ProgramItem>().Any())
            {
                var expected = list.Items.Contains(_viewModel.SelectedProgram) ? _viewModel.SelectedProgram : null;
                if (list.SelectedItem != expected) list.SetCurrentValue(ListBox.SelectedItemProperty, expected);
            }
            for (var i=0; i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++) Visit(System.Windows.Media.VisualTreeHelper.GetChild(element,i));
        }
        Visit(this);
    }

    private void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != sender || WorkspaceContent is null) return;
        Dispatcher.BeginInvoke(()=>EnsureSelectedTabVisible(WorkspaceTabs),System.Windows.Threading.DispatcherPriority.Loaded);
        if(_restoringReaderOrigin)return;
        FadeIn(WorkspaceContent);
        if (CommunicationTab.IsSelected) _viewModel.MarkCommunicationViewed();
        if (WorkDashboardTab.IsSelected || ManagementProcessTab.IsSelected) _ = _viewModel.RefreshWorkDashboardAsync();
    }

    private void ProjectContentTabs_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(e.OriginalSource!=sender || ProjectActivityTab is null)return;
        EnsureSelectedTabVisible(ProjectContentTabs);
        if(ProjectActivityTab.IsSelected)_=_viewModel.RefreshWorkDashboardAsync();
    }

    public void ShowPcJobs()
    {
        WorkspaceTabs.SelectedItem = PcConnectionTab;
        if (!VerificationDisplay.Quiet) _pcJobsPanel.FocusJobs();
    }
    private void OpenNoticeReceipts_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.NoticeReceiptFilter = (sender as FrameworkElement)?.Tag as string ?? "전체";
        if (_receiptWindow is { IsLoaded: true }) { _receiptWindow.Activate(); return; }
        _receiptWindow = new NoticeReceiptsWindow(_viewModel) { Owner = this };
        _receiptWindow.Closed += (_,_) => _receiptWindow = null;
        _receiptWindow.Show();
    }
    private async void OpenProjectGuide_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedProject is { } project)
            await _viewModel.Documents.OpenAsync(project.Path,Path.Combine(project.Path,"프로젝트_사용안내.md"),project.DisplayName);
    }
    private void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ToolStatusViewModel tool }) return;
        if (tool.RawName == "Jev Router") { Jev_Click(sender, e); return; }
        _viewModel.OpenTool(tool.Id);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _viewModel.RefreshAsync();
    private async void CommunicationSync_Click(object sender, RoutedEventArgs e) => await _viewModel.SyncCommunicationAsync(true);
    private void OpenMultiplayerOperator_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.BlockOperation() || !_viewModel.CanReadLiveStatus || _viewModel.ManualAdmissionClosed) return;
        var existing = System.Windows.Application.Current.Windows.OfType<MultiplayerOperatorWindow>().FirstOrDefault();
        if (existing is not null) { existing.Activate(); return; }
        new MultiplayerOperatorWindow(() => _viewModel.CanMutate && _viewModel.CanReadLiveStatus && !_viewModel.ManualAdmissionClosed) { Owner = this }.Show();
    }
    private async void RefreshServer_Click(object sender, RoutedEventArgs e) { await _viewModel.RefreshRosterAsync(true); await _viewModel.RefreshServerAsync(true); }
    private async void OpenServerGuide_Click(object sender,RoutedEventArgs e) => await _viewModel.Documents.OpenAsync(_viewModel.ServerRootPath,Path.Combine(_viewModel.ServerRootPath,"프로젝트_사용안내.md"),"멀티의 신 서버");
    private void OpenServerFolder_Click(object sender, RoutedEventArgs e) => _viewModel.OpenServerFolder();
    private void OpenServerMailbox_Click(object sender, RoutedEventArgs e) => _viewModel.OpenServerMailbox();
    private void OpenServerSource_Click(object sender, RoutedEventArgs e) => _viewModel.OpenServerRepository(false);
    private void OpenServerRelease_Click(object sender, RoutedEventArgs e) => _viewModel.OpenServerRepository(true);
    private async void LinkServerFolder_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        var dialog = new OpenFolderDialog { Title = "실제로 실행하는 멀티의 신 서버 폴더 선택" };
        if (dialog.ShowDialog(this) != true) return;
        _viewModel.ServerRootPath = dialog.FolderName;
        await _viewModel.RefreshRosterAsync(); await _viewModel.RefreshServerAsync(true);
        await _viewModel.SyncCommunicationAsync(true);
    }
    private void OpenCommunicationFolder_Click(object sender, RoutedEventArgs e) => _viewModel.OpenCommunicationFolder();
    private void OpenCollectedFile_Click(object sender, RoutedEventArgs e) => _viewModel.OpenCollectedFile();
    private async void LinkCommunicationProject_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        var project = _viewModel.SelectedCommunicationProject;
        if (project is null) return;
        var dialog = new OpenFolderDialog { Title = project.Name + "의 주 작업 폴더 선택", Multiselect = false };
        if (Directory.Exists(project.Root)) dialog.InitialDirectory = project.Root;
        if (dialog.ShowDialog(this) != true) return;
        _viewModel.LinkCommunicationProject(project.Id, dialog.FolderName);
        await _viewModel.SyncCommunicationAsync(true);
    }
    private async void Discover_Click(object sender, RoutedEventArgs e) => await _viewModel.DiscoverAsync();
    private async void ConsolidateRemote_Click(object sender, RoutedEventArgs e) => await _viewModel.ConsolidateRemoteStartupAsync();
    private async void EnsureRemote_Click(object sender, RoutedEventArgs e) => await _viewModel.EnsureRemoteRunningAsync();
    private async void StopRemote_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        if (MessageBox.Show(this, "원격 연결을 끄면 연결된 AI의 PC 작업도 끊깁니다. 이번 로그인 동안은 자동 복구를 멈추고, 다음 로그인에는 다시 켭니다.", "원격 연결 중지", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            await _viewModel.StopRemoteRunningAsync();
    }
    private void OpenProject_Click(object sender, RoutedEventArgs e) => _viewModel.OpenProject();
    private void OpenProgram_Click(object sender, RoutedEventArgs e) => _viewModel.OpenProgram();
    private async void LaunchProgram_Click(object sender, RoutedEventArgs e) => await _viewModel.ActivateSelectedProgramAsync();
    private void StopProgram_Click(object sender, RoutedEventArgs e) => _viewModel.StopProgram();

    private async void ChooseRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "프로젝트를 모아둔 폴더를 선택하세요", Multiselect = false };
        if (Directory.Exists(_viewModel.RootPath)) dialog.InitialDirectory = _viewModel.RootPath;
        if (dialog.ShowDialog(this) != true) return;
        _viewModel.RootPath = dialog.FolderName;
        await _viewModel.DiscoverAsync();
    }

    private async void ProjectFolder_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var folder = paths.FirstOrDefault(Directory.Exists);
        if (folder is null) return;
        _viewModel.RootPath = Directory.GetParent(folder)?.FullName ?? folder;
        await _viewModel.DiscoverAsync();
        _viewModel.SelectProjectByPath(folder);
        e.Handled = true;
    }

    private void Jev_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockRegisteredOperation())return;
        _viewModel.PrepareJevSession();
        if (_jevWindow is { IsLoaded: true }) { _jevWindow.Activate(); return; }
        _jevWindow = new JevControlWindow(_viewModel) { Owner = this };
        _jevWindow.Closed += (_, _) => _jevWindow = null;
        _jevWindow.Show();
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        var result = await _installationService.InstallAsync(Environment.ProcessPath ?? string.Empty, CancellationToken.None);
        MessageBox.Show(this, result.Detail + Environment.NewLine + result.InstallPath, "관제탑 설치", MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private static string ResolveInstallPath()
    {
        var registered = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", "AIControlTower", null) as string;
        if (!string.IsNullOrWhiteSpace(registered))
        {
            var executable = registered.Trim().Trim('"');
            if (Path.GetFileName(executable).Equals("AIControlTower.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(executable))
                return Path.GetDirectoryName(executable)!;
        }
        var preferred = @"D:\A_KJ\AI\Applications\AIControlTower";
        if (File.Exists(Path.Combine(preferred, "AIControlTower.exe"))) return preferred;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIControlTower");
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        var path = ResolveInstallPath();
        if (MessageBox.Show(this, "관리 화면의 자동 시작을 제거합니다.\n원격 연결·자동 복구·프로젝트 자료와 실행 파일은 유지합니다.\n\n" + path, "관제탑 제거", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        var result = await _installationService.UninstallAsync(path, CancellationToken.None);
        MessageBox.Show(this, result.Detail, "관제탑 제거", MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if(_viewModel.BlockOperation())return;
        var result = await _installationService.RestoreDesktopCommanderStartupAsync(ResolveInstallPath(), CancellationToken.None);
        MessageBox.Show(this, result.Detail, "공유 연결 복구", MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }
}
