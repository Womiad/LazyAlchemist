using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

internal sealed class DashboardForm : Form
{
    private readonly Label serviceLabel = new();
    private readonly Label unityLabel = new();
    private readonly Label stateLabel = new();
    private readonly Label participantA = new();
    private readonly Label participantB = new();
    private readonly Button captureButton = new();
    private readonly CheckBox feedbackToggle = new();
    private readonly CancellationTokenSource shutdown = new();
    private UdpClient statusSocket;
    private bool changingFeedbackFromStatus;

    public DashboardForm(string fingerprint, IReadOnlyList<IPAddress> addresses)
    {
        Text = "H20 生理資料連線與同步設定";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(760, 420);
        MinimumSize = new Size(720, 400);
        Font = new Font("Microsoft JhengHei UI", 10f);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 9,
            AutoSize = false
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        for (int i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        layout.Controls.Add(new Label { Text = "H20 生理同步狀態", Font = new Font(Font, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);

        serviceLabel.Text = "PC WSS 接收服務：啟動中｜配對碼：LAZY-H20｜埠：43828";
        AddRow(layout, serviceLabel, 1);
        AddRow(layout, new TextBox { Text = "PC 內網 IP：" + (addresses.Count == 0 ? "請檢查網路連線" : string.Join("、", addresses)), ReadOnly = true }, 2);
        AddRow(layout, new TextBox { Text = "憑證 SHA-256：" + fingerprint, ReadOnly = true }, 3);
        AddRow(layout, participantA, 4);
        AddRow(layout, participantB, 5);
        AddRow(layout, stateLabel, 6);
        unityLabel.Text = "Unity：等待遊戲連線";
        AddRow(layout, unityLabel, 7);

        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight };
        captureButton.Text = "開始採集";
        captureButton.Width = 125;
        captureButton.Click += (_, _) => SendUnityCommand(captureButton.Text == "開始採集" ? "start" : "stop");
        feedbackToggle.Text = "採用生理同步回饋／技能獎勵";
        feedbackToggle.AutoSize = true;
        feedbackToggle.Checked = true;
        feedbackToggle.CheckedChanged += (_, _) =>
        {
            if (!changingFeedbackFromStatus) SendUnityCommand("feedback", feedbackToggle.Checked);
        };
        controls.Controls.Add(captureButton);
        controls.Controls.Add(feedbackToggle);
        AddRow(layout, controls, 8);
        Controls.Add(layout);

        participantA.Text = "參與者 A：等待手機";
        participantB.Text = "參與者 B：等待手機";
        stateLabel.Text = "同步狀態：Unity 尚未回報";
        statusSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 43830));
        _ = ReceiveUnityStatusAsync(shutdown.Token);
        FormClosed += (_, _) =>
        {
            shutdown.Cancel();
            statusSocket.Close();
        };
    }

    public void SetPhoneStatus(string slot, bool connected, string status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            var label = slot == "A" ? participantA : participantB;
            label.Text = $"參與者 {slot}：{(connected ? status : "手機未連線")}";
        });
    }

    public void SetServiceStatus(string status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => serviceLabel.Text = $"{status}｜配對碼：LAZY-H20｜WSS 埠：43828");
    }

    private async Task ReceiveUnityStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var packet = await statusSocket.ReceiveAsync(cancellationToken);
                using var json = JsonDocument.Parse(packet.Buffer);
                var root = json.RootElement;
                if (root.GetProperty("type").GetString() != "unityStatus") continue;
                string state = root.GetProperty("state").GetString() ?? "等待中";
                bool capturing = root.GetProperty("capturing").GetBoolean();
                bool feedback = root.GetProperty("feedbackEnabled").GetBoolean();
                bool valid = root.GetProperty("validSignals").GetBoolean();
                float score = root.GetProperty("synchronyScore").GetSingle();
                string a = root.GetProperty("participantA").GetString() ?? "參與者 A：無資料";
                string b = root.GetProperty("participantB").GetString() ?? "參與者 B：無資料";
                if (IsDisposed || !IsHandleCreated) continue;
                BeginInvoke(() =>
                {
                    unityLabel.Text = $"Unity：已連線｜訊號：{(valid ? "可用" : "等待／檢查中")}";
                    participantA.Text = a;
                    participantB.Text = b;
                    stateLabel.Text = $"同步狀態：{state}｜分數：{score:F2}";
                    captureButton.Text = capturing ? "停止採集" : "開始採集";
                    changingFeedbackFromStatus = true;
                    feedbackToggle.Checked = feedback;
                    changingFeedbackFromStatus = false;
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private static void AddRow(TableLayoutPanel layout, Control control, int row)
    {
        control.Dock = DockStyle.Fill;
        control.Margin = new Padding(3, 4, 3, 4);
        layout.Controls.Add(control, 0, row);
    }

    private static void SendUnityCommand(string action, bool enabled = false)
    {
        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "command", action, enabled }));
        using var sender = new UdpClient();
        sender.Send(data, data.Length, new IPEndPoint(IPAddress.Loopback, 43829));
    }
}
