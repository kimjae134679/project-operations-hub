using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AIControlTower.Services;

namespace AIControlTower;

/// <summary>Explicit operator window; all commands are fixed, authenticated SSH requests.</summary>
public sealed class MultiplayerOperatorWindow : Window
{
    private readonly Func<bool> _allowed;
    private readonly MultiplayerOperatorClient _client = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly TextBox _host = new(), _script = new(), _socket = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock _counts = new() { Margin = new Thickness(0, 8, 0, 8), FontWeight = FontWeights.SemiBold };
    private readonly Button _connect = new() { Content = "연결 / 갱신" }, _save = new() { Content = "연결 저장" },
        _abort = new() { Content = "선택 경기 강제 종료", IsEnabled = false };
    private readonly DataGrid _rooms = MakeGrid(), _players = MakeGrid();
    private MultiplayerOperatorConnection? _connection;
    private MultiplayerOperatorSnapshot? _snapshot;
    private bool _busy, _mutating, _closed, _loading;

    public MultiplayerOperatorWindow(Func<bool> allowed)
    {
        _allowed = allowed;
        Title = "멀티의 신 · 운영 서버 제어";
        Width = 960; Height = 760; MinWidth = 720; MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "운영 서버 연결", FontSize = 20, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock
        {
            Text = "기존 SSH 접속 이름과 서버의 관리자 스크립트·소켓 경로를 한 번 연결합니다. 비밀번호나 키를 이 창에 입력하지 않습니다.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10)
        });
        top.Children.Add(Field("SSH 접속 이름", _host, "SSH 설정의 호스트 별칭 또는 사용자@호스트"));
        top.Children.Add(Field("관리 스크립트 경로", _script, "서버의 절대 경로 /…/operator_admin.py"));
        top.Children.Add(Field("관리 소켓 경로", _socket, "서버의 비공개 상태 폴더 /…/operator.sock"));
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var button in new[] { _connect, _save, _abort })
        {
            button.Padding = new Thickness(12, 8, 12, 8);
            button.Margin = new Thickness(0, 0, 8, 0);
            bar.Children.Add(button);
        }
        top.Children.Add(bar); top.Children.Add(_status); top.Children.Add(_counts);

        AddColumn(_rooms, "방 번호", "RoomId", 80);
        AddColumn(_rooms, "모드", "ModeLabel", 100);
        AddColumn(_rooms, "상태", "PhaseLabel", 115);
        AddColumn(_rooms, "경과 시간", "ElapsedLabel", 90);
        AddColumn(_rooms, "인원", "CountLabel", 120);
        AddColumn(_rooms, "참가자 (관전·연결 끊김 포함)", "Members", 1, true);
        AddColumn(_players, "닉네임", "Nickname", 1, true);
        AddColumn(_players, "길드", "GuildLabel", 140);
        AddColumn(_players, "상태", "StatusLabel", 180);
        AddColumn(_players, "경과 시간", "ElapsedLabel", 100);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "경기 목록", Content = _rooms });
        tabs.Items.Add(new TabItem { Header = "접속자 목록", Content = _players });
        root.Children.Add(tabs);
        Content = root;

        _loading = true;
        if (MultiplayerOperatorConnection.Load() is { } saved)
        {
            _host.Text = saved.Host; _script.Text = saved.Script; _socket.Text = saved.Socket;
        }
        _loading = false;
        foreach (var box in new[] { _host, _script, _socket })
            box.TextChanged += (_, _) => { if (!_loading) InvalidateConnection(); };
        _rooms.SelectionChanged += (_, _) => UpdateButtons();
        _connect.Click += async (_, _) => await ConnectAsync();
        _save.Click += (_, _) => SaveConnection();
        _abort.Click += async (_, _) => await AbortSelectedAsync();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { if (Input().IsValid && _allowed()) await ConnectAsync(); };
        Closing += (_, e) =>
        {
            if (_mutating && !_closed)
            {
                e.Cancel = true;
                _status.Text = "종료 명령 결과를 확인 중입니다. 확인 후 창을 닫아 주세요.";
            }
        };
        Closed += (_, _) => { _closed = true; _timer.Stop(); _lifetime.Cancel(); };
        _status.Text = "운영 서버 연결 전 · 경기 종료 비활성화";
        UpdateButtons();
    }

    private static DataGrid MakeGrid() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single,
        SelectionUnit = DataGridSelectionUnit.FullRow, CanUserAddRows = false, CanUserDeleteRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, CanUserReorderColumns = false,
        Margin = new Thickness(0, 6, 0, 0)
    };

    private static void AddColumn(DataGrid grid, string label, string property, double width, bool star = false) =>
        grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(property),
            Width = new DataGridLength(width, star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel) });

    private static FrameworkElement Field(string label, TextBox box, string hint)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        box.ToolTip = hint;
        box.Padding = new Thickness(6);
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        Grid.SetColumn(box, 1); row.Children.Add(box);
        return row;
    }

    private MultiplayerOperatorConnection Input() => new(_host.Text.Trim(), _script.Text.Trim(), _socket.Text.Trim());

    private void InvalidateConnection()
    {
        _timer.Stop(); _connection = null; ClearSnapshot();
        _status.Text = "연결 설정이 바뀌었습니다. 다시 연결해 주세요.";
        UpdateButtons();
    }

    private void ClearSnapshot()
    {
        _snapshot = null; _rooms.ItemsSource = null; _players.ItemsSource = null; _counts.Text = "";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var allowed = !_closed && _allowed();
        _connect.IsEnabled = !_busy && allowed;
        _host.IsEnabled = _script.IsEnabled = _socket.IsEnabled = !_busy && allowed;
        _save.IsEnabled = !_busy && allowed && _connection is not null && _snapshot is not null;
        _abort.IsEnabled = !_busy && allowed && _connection is not null &&
            _snapshot is { } snap && DateTimeOffset.UtcNow - snap.ObservedAt <= TimeSpan.FromSeconds(30) &&
            _rooms.SelectedItem is MultiplayerOperatorRoom { CanAbort: true, Phase: "playing" };
    }

    private void ShowSnapshot(MultiplayerOperatorSnapshot snapshot)
    {
        var selected = _rooms.SelectedItem as MultiplayerOperatorRoom;
        _snapshot = snapshot;
        _rooms.ItemsSource = snapshot.Rooms;
        _players.ItemsSource = snapshot.Players;
        if (selected is not null)
            _rooms.SelectedItem = snapshot.Rooms.FirstOrDefault(r => r.RoomId == selected.RoomId && r.GameId == selected.GameId);
        _counts.Text = $"접속자 {snapshot.Players.Count}명 · 진행 중 경기 {snapshot.Rooms.Count(r => r.Phase == "playing")}개 · 대기방 {snapshot.Rooms.Count(r => r.Phase == "waiting")}개";
        _status.Text = "운영 서버 응답 확인 · " + snapshot.ObservedAt.ToLocalTime().ToString("HH:mm:ss") + " · 3초마다 갱신";
        UpdateButtons();
    }

    private async Task ConnectAsync()
    {
        if (_busy || !_allowed() || _closed) return;
        _timer.Stop(); _connection = null; ClearSnapshot();
        var input = Input();
        if (!input.IsValid)
        {
            _status.Text = "SSH 접속 이름과 두 절대 경로를 확인해 주세요.";
            return;
        }
        _connection = input;
        await RefreshAsync();
        if (!_closed && _snapshot is not null && _allowed()) _timer.Start();
    }

    private void SaveConnection()
    {
        if (_busy || !_allowed() || _snapshot is null || _connection is null) return;
        try { _connection.Save(); _status.Text = "운영 서버 연결 설정을 이 PC에 저장했습니다."; }
        catch (Exception) { _status.Text = "설정을 저장할 수 없습니다. 현재 연결은 유지합니다."; }
    }

    private async Task RefreshAsync()
    {
        if (_busy || _closed) return;
        if (!_allowed())
        {
            _timer.Stop(); ClearSnapshot(); _status.Text = "현재 실행 모드에서는 운영 서버 제어가 허용되지 않습니다."; return;
        }
        if (_connection is not { } connection) return;
        _busy = true; UpdateButtons();
        try { ShowSnapshot(await _client.SnapshotAsync(connection, _lifetime.Token)); }
        catch (Exception ex)
        {
            ClearSnapshot();
            if (!_closed) _status.Text = ErrorText(ex) + " · 경기 종료 비활성화";
        }
        finally { _busy = false; UpdateButtons(); }
    }

    private async Task AbortSelectedAsync()
    {
        if (!_abort.IsEnabled || !_allowed() || _connection is not { } connection ||
            _rooms.SelectedItem is not MultiplayerOperatorRoom room) return;
        _busy = true; _mutating = true; _timer.Stop(); UpdateButtons();
        string? message = null;
        try
        {
            var confirm = MessageBox.Show(this,
                $"방 {room.RoomId} · {room.ModeLabel}\n{room.Members}\n\n이 경기만 강제 종료할까요?\n재접속 예약을 해제하고 경기 연결을 닫습니다. 승패·보상을 임의 반영하지 않습니다.",
                "경기 강제 종료 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes || !_allowed()) return;
            _status.Text = $"방 {room.RoomId} 종료 요청 중…";
            try
            {
                var released = await _client.AbortAsync(connection, room, _lifetime.Token);
                message = $"서버가 방 {room.RoomId} 제거와 {released}개 경기 연결 해제를 확인했습니다.";
            }
            catch (Exception ex)
            {
                message = "종료 결과 미확정 · " + ErrorText(ex) + " · 자동 재실행하지 않습니다.";
            }
            try
            {
                ShowSnapshot(await _client.SnapshotAsync(connection, _lifetime.Token));
                if (_snapshot!.Rooms.Any(r => r.RoomId == room.RoomId && r.GameId == room.GameId))
                    message += " 현재 목록에 해당 경기가 남아 있습니다.";
                else
                    message += " 현재 목록에서 대상 경기가 사라졌습니다.";
            }
            catch (Exception)
            {
                ClearSnapshot();
                message += " 최신 목록 확인 실패.";
            }
            _status.Text = message;
            MessageBox.Show(this, message, "경기 종료 결과", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _mutating = false; _busy = false;
            if (!_closed && _allowed() && _connection is not null) _timer.Start();
            UpdateButtons();
        }
    }

    private static string ErrorText(Exception ex) => ex is MultiplayerOperatorException op ? op.Code switch
    {
        "invalid_connection" => "연결 설정을 확인하세요.",
        "ssh_missing" => "Windows OpenSSH 클라이언트가 설치되어 있지 않습니다.",
        "busy" => "서버가 사용 중입니다. 현재 목록을 다시 확인하세요.",
        "stale_room" => "경기가 이미 바뀌었거나 종료되었습니다.",
        "not_abortable" => "진행 중인 미정산 경기가 아닙니다.",
        "membership_changed" => "참가자 상태가 바뀌어 요청을 거부했습니다.",
        "operation_uncertain" => "서버 처리 결과를 확인할 수 없습니다.",
        _ => "SSH 연결 또는 관리자 서비스 확인 실패 · 호스트 키, 인증 및 관리자 경로를 확인하세요."
    } : ex is OperationCanceledException ? "응답 시간 초과 또는 연결 취소." : "관리자 응답 형식 또는 연결 오류.";
}
