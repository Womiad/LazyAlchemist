using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Platform-neutral two-participant H10 synchrony core. A phone/BLE bridge feeds
/// PC-clock-aligned RR samples through SubmitRrInterval; this component owns the
/// session lifecycle, HRV windows, abstract feedback and optional PC status GUI.
/// </summary>
public sealed class H20PhysiologicalSync : MonoBehaviour
{
    public enum ParticipantSlot : byte { A, B }

    public enum FeedbackState : byte
    {
        Stopped,
        WaitingForSensor,
        WaitingForClock,
        SignalUnavailable,
        FeedbackDisabled,
        Developing,
        Synchronized
    }

    public readonly struct Snapshot
    {
        public readonly FeedbackState State;
        public readonly float SynchronyScore;
        public readonly bool HasValidSignals;

        public Snapshot(FeedbackState state, float synchronyScore, bool hasValidSignals)
        {
            State = state;
            SynchronyScore = synchronyScore;
            HasValidSignals = hasValidSignals;
        }
    }

    private struct RrSample
    {
        public double PcTimestamp;
        public float Milliseconds;
        public bool QualityGood;
    }

    private struct FeaturePair
    {
        public float Armssd, Brmssd, Apnn50, Bpnn50;
    }

    private sealed class ParticipantStream
    {
        public readonly List<RrSample> Samples = new();
        public bool BridgeConnected;
        public bool ClockSynchronized;
        public bool LastQualityGood;
        public float ClockUncertaintyMilliseconds = float.PositiveInfinity;
        public double LastSampleTimestamp = double.NegativeInfinity;
        public int SampleCount;
        public string BridgeStatus = "尚未連線";
        public float Rmssd;
        public float Pnn50;
    }

    private const string StateMessage = "LazyAlchemist.H20AbstractState.v1";

    [Header("Lifecycle")]
    [SerializeField] private bool autoStartOnAwake;
    [SerializeField] private bool applySkillCooldownReward = true;
    [SerializeField, Range(0.1f, 1f)] private float skillCooldownMultiplier = 0.5f;

    [Header("Synchrony parameters - freeze before formal collection")]
    [SerializeField, Min(20f)] private float slidingWindowSeconds = 30f;
    [SerializeField, Min(1f)] private float featureIntervalSeconds = 5f;
    [SerializeField, Min(0f)] private float maximumLagSeconds = 10f;
    [SerializeField, Range(4, 60)] private int pairWindowCount = 12;
    [SerializeField, Range(4, 30)] private int minimumPairCount = 8;
    [SerializeField, Range(-1f, 1f)] private float synchronyThreshold = 0.6f;
    [SerializeField, Min(10f)] private float maximumClockUncertaintyMilliseconds = 500f;

    public static H20PhysiologicalSync Instance { get; private set; }
    public event Action<Snapshot> SynchronyChanged;
    public event Action<ParticipantSlot, float, bool, double> RrSampleReceived;
    public event Action SynchronyQualified;

    public bool IsCapturing { get; private set; }
    public bool FeedbackEnabled => feedbackEnabled;
    public FeedbackState CurrentState { get; private set; } = FeedbackState.Stopped;
    public float CurrentSynchronyScore { get; private set; }
    public bool HasValidSignals { get; private set; }

    private readonly ParticipantStream[] participants = { new ParticipantStream(), new ParticipantStream() };
    private readonly List<FeaturePair> featurePairs = new();
    private bool feedbackEnabled = true;
    private bool stateHandlerRegistered;
    private bool disconnectHandlerRegistered;
    private ulong stateSenderClientId = ulong.MaxValue;
    private double nextFeatureTimestamp;
    private int lastPairedACount = -1;
    private int lastPairedBCount = -1;
    private UdpClient bridgeUdp;
    private UdpClient dashboardUdp;
    private Thread bridgeThread;
    private readonly ConcurrentQueue<string> bridgeMessages = new();
    private volatile bool bridgeListenerRunning;
    private string bridgeListenerStatus = "手機接收端未啟動";
    private bool bridgeClockOffsetSet;
    private double bridgeClockOffsetSeconds;
    private double nextDashboardStatusTime;

    [Serializable]
    private sealed class BridgeMessage
    {
        public string type;
        public string slot;
        public bool connected;
        public string status;
        public float uncertaintyMs;
        public bool synchronized;
        public double hostTimestampMs;
        public float rrMs;
        public bool qualityGood;
        public string action;
        public bool enabled;
    }

    [Serializable]
    private sealed class DashboardStatus
    {
        public string type = "unityStatus";
        public string state;
        public bool capturing;
        public bool feedbackEnabled;
        public bool validSignals;
        public float synchronyScore;
        public string participantA;
        public string participantB;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => Instance = null;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
        SetSkillReward(false);
        StartBridgeListener();
        if (autoStartOnAwake) StartCapture();
    }

    private void Update()
    {
        RegisterNetworkHandler();
        ProcessBridgeMessages();
        if (Time.realtimeSinceStartupAsDouble >= nextDashboardStatusTime)
        {
            nextDashboardStatusTime = Time.realtimeSinceStartupAsDouble + 0.5d;
            SendDashboardStatus();
        }
        if (!IsCapturing) return;

        double now = Time.realtimeSinceStartupAsDouble;
        if (now < nextFeatureTimestamp) return;
        nextFeatureTimestamp = now + Mathf.Max(1f, featureIntervalSeconds);
        TrimSamples(now);

        if (!TryComputeFeature(participants[0], now)
            || !TryComputeFeature(participants[1], now))
        {
            featurePairs.Clear();
            lastPairedACount = lastPairedBCount = -1;
            if (!feedbackEnabled)
            {
                SetSnapshot(FeedbackState.FeedbackDisabled, 0f, false);
                return;
            }

            bool bothClocked = participants[0].ClockSynchronized && participants[1].ClockSynchronized;
            bool anySamples = participants[0].SampleCount > 0 || participants[1].SampleCount > 0;
            var state = !anySamples ? FeedbackState.WaitingForSensor
                : !bothClocked ? FeedbackState.WaitingForClock
                : FeedbackState.SignalUnavailable;
            SetSnapshot(state, 0f, false);
            return;
        }

        if (!feedbackEnabled)
        {
            SetSnapshot(FeedbackState.FeedbackDisabled, 0f, true);
            return;
        }

        if (participants[0].SampleCount == lastPairedACount
            || participants[1].SampleCount == lastPairedBCount)
            return;

        featurePairs.Add(new FeaturePair
        {
            Armssd = participants[0].Rmssd,
            Brmssd = participants[1].Rmssd,
            Apnn50 = participants[0].Pnn50,
            Bpnn50 = participants[1].Pnn50
        });
        lastPairedACount = participants[0].SampleCount;
        lastPairedBCount = participants[1].SampleCount;
        while (featurePairs.Count > Mathf.Max(pairWindowCount, minimumPairCount + 1)) featurePairs.RemoveAt(0);

        if (!TryCalculateSynchrony(out float score))
        {
            SetSnapshot(FeedbackState.Developing, 0f, true);
            return;
        }

        SetSnapshot(score >= synchronyThreshold ? FeedbackState.Synchronized : FeedbackState.Developing, score, true);
    }

    private void OnEnable() => RegisterNetworkHandler();

    private void OnDisable()
    {
        StopBridgeListener();
        StopCapture();
        SetSkillReward(false);
        SetSnapshot(FeedbackState.Stopped, 0f, false);
        UnregisterNetworkHandler();
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private void StartBridgeListener()
    {
        if (!IsDesktopGuiPlatform() || bridgeListenerRunning) return;
        try
        {
            bridgeUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 43829));
            dashboardUdp = new UdpClient();
            bridgeListenerRunning = true;
            bridgeListenerStatus = "等待手機橋接服務（UDP 43829）";
            bridgeThread = new Thread(BridgeReceiveLoop) { IsBackground = true, Name = "H20 phone bridge receiver" };
            bridgeThread.Start();
        }
        catch (Exception exception)
        {
            bridgeListenerStatus = $"接收端啟動失敗：{exception.Message}";
            Debug.LogWarning($"H20 phone receiver could not start: {exception.Message}");
        }
    }

    private void StopBridgeListener()
    {
        bridgeListenerRunning = false;
        bridgeUdp?.Close();
        bridgeUdp = null;
        dashboardUdp?.Close();
        dashboardUdp = null;
        if (bridgeThread != null && bridgeThread.IsAlive) bridgeThread.Join(200);
        bridgeThread = null;
    }

    private void BridgeReceiveLoop()
    {
        while (bridgeListenerRunning)
        {
            try
            {
                var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
                byte[] data = bridgeUdp.Receive(ref endpoint);
                bridgeMessages.Enqueue(Encoding.UTF8.GetString(data));
            }
            catch (SocketException) { if (bridgeListenerRunning) Thread.Sleep(20); }
            catch (ObjectDisposedException) { break; }
        }
    }

    private void ProcessBridgeMessages()
    {
        while (bridgeMessages.TryDequeue(out string json))
        {
            BridgeMessage message;
            try { message = JsonUtility.FromJson<BridgeMessage>(json); }
            catch (Exception) { continue; }
            if (message == null) continue;
            if (message.type == "command")
            {
                switch (message.action)
                {
                    case "start": StartCapture(); break;
                    case "stop": StopCapture(); break;
                    case "feedback": SetFeedbackEnabled(message.enabled); break;
                }
                continue;
            }
            if (!Enum.TryParse(message.slot, true, out ParticipantSlot slot)) continue;
            switch (message.type)
            {
                case "bridge":
                    SetBridgeStatus(slot, message.connected, message.status);
                    if (!message.connected) SetClockSyncStatus(slot, float.PositiveInfinity, false);
                    bridgeListenerStatus = "手機橋接服務已連線";
                    break;
                case "clock":
                    SetBridgeStatus(slot, true, "手機已連線");
                    SetClockSyncStatus(slot, message.uncertaintyMs, message.synchronized);
                    break;
                case "rr":
                    double unityNow = Time.realtimeSinceStartupAsDouble;
                    double bridgeTimestamp = message.hostTimestampMs / 1000d;
                    if (!bridgeClockOffsetSet)
                    {
                        bridgeClockOffsetSeconds = unityNow - bridgeTimestamp;
                        bridgeClockOffsetSet = true;
                    }
                    SubmitRrInterval(slot, bridgeTimestamp + bridgeClockOffsetSeconds, message.rrMs, message.qualityGood);
                    break;
            }
        }
    }

    private void SendDashboardStatus()
    {
        if (dashboardUdp == null) return;
        var payload = new DashboardStatus
        {
            state = StateName(CurrentState),
            capturing = IsCapturing,
            feedbackEnabled = feedbackEnabled,
            validSignals = HasValidSignals,
            synchronyScore = CurrentSynchronyScore,
            participantA = BuildParticipantStatus(ParticipantSlot.A, "A"),
            participantB = BuildParticipantStatus(ParticipantSlot.B, "B")
        };
        byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));
        try { dashboardUdp.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, 43830)); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Starts a session after consent and phone bridges are ready.</summary>
    public void StartCapture()
    {
        if (IsCapturing) return;
        IsCapturing = true;
        ResetStreams();
        nextFeatureTimestamp = Time.realtimeSinceStartupAsDouble;
        SetSkillReward(false);
        SetSnapshot(FeedbackState.WaitingForSensor, 0f, false);
    }

    /// <summary>Stops the session and informs the VR host that feedback is no longer active.</summary>
    public void StopCapture()
    {
        if (!IsCapturing) return;
        IsCapturing = false;
        ResetStreams();
        SetSkillReward(false);
        SetSnapshot(FeedbackState.Stopped, 0f, false);
    }

    /// <summary>Use false for the voice-only condition; sample capture can continue for research logging.</summary>
    public void SetFeedbackEnabled(bool enabled)
    {
        feedbackEnabled = enabled;
        if (!enabled) SetSnapshot(FeedbackState.FeedbackDisabled, 0f, HasValidSignals);
        else SetSnapshot(FeedbackState.WaitingForSensor, 0f, false);
    }

    /// <summary>
    /// Marks a phone bridge connected/disconnected. Its status is shown in the PC GUI.
    /// No names or individual heart-rate values are needed.
    /// </summary>
    public void SetBridgeStatus(ParticipantSlot slot, bool connected, string status)
    {
        if (!IsValidSlot(slot)) return;
        var stream = GetStream(slot);
        stream.BridgeConnected = connected;
        stream.BridgeStatus = string.IsNullOrWhiteSpace(status)
            ? (connected ? "已連線" : "未連線") : status;
        if (!connected) stream.LastQualityGood = false;
    }

    /// <summary>
    /// Sets clock alignment quality from the phone-to-PC ping/pong synchronizer.
    /// Timestamps passed to SubmitRrInterval must already use the PC monotonic clock.
    /// </summary>
    public void SetClockSyncStatus(ParticipantSlot slot, float uncertaintyMilliseconds, bool synchronized)
    {
        if (!IsValidSlot(slot)) return;
        var stream = GetStream(slot);
        stream.ClockUncertaintyMilliseconds = uncertaintyMilliseconds;
        stream.ClockSynchronized = synchronized && IsFinite(uncertaintyMilliseconds)
            && uncertaintyMilliseconds <= maximumClockUncertaintyMilliseconds;
    }

    /// <summary>
    /// Feeds one RR interval, in milliseconds, timestamped on the shared PC monotonic clock.
    /// A phone bridge should map its elapsed-realtime timestamp to this clock before calling.
    /// </summary>
    public void SubmitRrInterval(
        ParticipantSlot slot,
        double pcTimestampSeconds,
        float rrMilliseconds,
        bool signalQualityGood = true)
    {
        if (!IsCapturing || !IsValidSlot(slot)) return;
        var stream = GetStream(slot);
        bool validRr = IsFinite(rrMilliseconds) && rrMilliseconds >= 250f && rrMilliseconds <= 2500f;
        bool validTimestamp = !double.IsNaN(pcTimestampSeconds) && !double.IsInfinity(pcTimestampSeconds);
        double now = Time.realtimeSinceStartupAsDouble;
        validTimestamp &= pcTimestampSeconds <= now + maximumClockUncertaintyMilliseconds / 1000d + 0.25d
            && pcTimestampSeconds >= now - slidingWindowSeconds * 2d;
        bool good = signalQualityGood && validRr && validTimestamp;
        RrSampleReceived?.Invoke(slot, rrMilliseconds, good, pcTimestampSeconds);
        if (!validRr || !validTimestamp)
        {
            stream.LastQualityGood = false;
            return;
        }

        stream.Samples.Add(new RrSample
        {
            PcTimestamp = pcTimestampSeconds,
            Milliseconds = rrMilliseconds,
            QualityGood = good
        });
        stream.Samples.Sort((left, right) => left.PcTimestamp.CompareTo(right.PcTimestamp));
        stream.LastQualityGood = good;
        stream.LastSampleTimestamp = pcTimestampSeconds;
        stream.SampleCount++;
    }

    private ParticipantStream GetStream(ParticipantSlot slot) => participants[(int)slot];
    private static bool IsValidSlot(ParticipantSlot slot) => slot == ParticipantSlot.A || slot == ParticipantSlot.B;

    private void TrimSamples(double now)
    {
        double cutoff = now - slidingWindowSeconds;
        foreach (var stream in participants)
            stream.Samples.RemoveAll(sample => sample.PcTimestamp < cutoff);
    }

    private bool TryComputeFeature(ParticipantStream stream, double now)
    {
        if (!stream.BridgeConnected || !stream.ClockSynchronized || !stream.LastQualityGood
            || stream.ClockUncertaintyMilliseconds > maximumClockUncertaintyMilliseconds
            || now - stream.LastSampleTimestamp > 10d || stream.Samples.Count < 10
            || now - stream.Samples[0].PcTimestamp < slidingWindowSeconds * 0.65d)
            return false;

        for (int i = 0; i < stream.Samples.Count; i++)
            if (!stream.Samples[i].QualityGood) return false;

        double sumSquares = 0d;
        int overFifty = 0;
        int differences = 0;
        for (int i = 1; i < stream.Samples.Count; i++)
        {
            float difference = stream.Samples[i].Milliseconds - stream.Samples[i - 1].Milliseconds;
            sumSquares += difference * difference;
            if (Mathf.Abs(difference) > 50f) overFifty++;
            differences++;
        }
        if (differences == 0) return false;

        stream.Rmssd = Mathf.Sqrt((float)(sumSquares / differences));
        stream.Pnn50 = overFifty * 100f / differences;
        return IsFinite(stream.Rmssd) && IsFinite(stream.Pnn50);
    }

    private bool TryCalculateSynchrony(out float score)
    {
        score = 0f;
        if (featurePairs.Count < minimumPairCount + 1) return false;
        int maxLag = Mathf.Min(
            Mathf.RoundToInt(maximumLagSeconds / Mathf.Max(1f, featureIntervalSeconds)),
            featurePairs.Count - minimumPairCount - 1);
        float best = -1f;
        bool found = false;
        for (int lag = -maxLag; lag <= maxLag; lag++)
        {
            bool hasRmssd = TryPearson(0, lag, out float rmssd);
            bool hasPnn50 = TryPearson(1, lag, out float pnn50);
            if (!hasRmssd && !hasPnn50) continue;
            float lagScore = hasRmssd && hasPnn50 ? (rmssd + pnn50) * 0.5f : hasRmssd ? rmssd : pnn50;
            best = Mathf.Max(best, lagScore);
            found = true;
        }
        score = best;
        return found;
    }

    private bool TryPearson(int feature, int lag, out float correlation)
    {
        correlation = 0f;
        int start = Mathf.Max(1, 1 - lag);
        int end = Mathf.Min(featurePairs.Count, featurePairs.Count - lag);
        int count = end - start;
        if (count < minimumPairCount) return false;

        double meanA = 0d, meanB = 0d;
        for (int i = start; i < end; i++)
        {
            meanA += GetDelta(i, feature, true);
            meanB += GetDelta(i + lag, feature, false);
        }
        meanA /= count;
        meanB /= count;

        double covariance = 0d, varianceA = 0d, varianceB = 0d;
        for (int i = start; i < end; i++)
        {
            double a = GetDelta(i, feature, true) - meanA;
            double b = GetDelta(i + lag, feature, false) - meanB;
            covariance += a * b;
            varianceA += a * a;
            varianceB += b * b;
        }
        if (varianceA < 1e-6d || varianceB < 1e-6d) return false;
        correlation = Mathf.Clamp((float)(covariance / Math.Sqrt(varianceA * varianceB)), -1f, 1f);
        return IsFinite(correlation);
    }

    private float GetDelta(int index, int feature, bool participantA)
    {
        var current = featurePairs[index];
        var previous = featurePairs[index - 1];
        if (feature == 0)
            return participantA ? current.Armssd - previous.Armssd : current.Brmssd - previous.Brmssd;
        return participantA ? current.Apnn50 - previous.Apnn50 : current.Bpnn50 - previous.Bpnn50;
    }

    private void ResetStreams()
    {
        foreach (var stream in participants)
        {
            stream.Samples.Clear();
            stream.LastQualityGood = false;
            stream.LastSampleTimestamp = double.NegativeInfinity;
            stream.SampleCount = 0;
            stream.Rmssd = stream.Pnn50 = 0f;
        }
        featurePairs.Clear();
        lastPairedACount = lastPairedBCount = -1;
    }

    private void SetSnapshot(FeedbackState state, float score, bool valid)
    {
        bool changed = CurrentState != state || Mathf.Abs(CurrentSynchronyScore - score) >= 0.01f || HasValidSignals != valid;
        bool becameSynchronized = CurrentState != FeedbackState.Synchronized && state == FeedbackState.Synchronized;
        CurrentState = state;
        CurrentSynchronyScore = score;
        HasValidSignals = valid;
        SetSkillReward(state == FeedbackState.Synchronized && valid && feedbackEnabled);
        if (changed) SynchronyChanged?.Invoke(new Snapshot(state, score, valid));
        if (becameSynchronized && feedbackEnabled) SynchronyQualified?.Invoke();
        SendAbstractStateToHost();
    }

    private void SetSkillReward(bool active)
    {
        if (applySkillCooldownReward)
            TestStage1ActionCooldown.SetSynchronySkillMultiplier(active, skillCooldownMultiplier);
    }

    private void RegisterNetworkHandler()
    {
        var network = NetworkManager.Singleton;
        if (stateHandlerRegistered || network == null || !network.IsListening || !network.IsServer) return;
        network.CustomMessagingManager.RegisterNamedMessageHandler(StateMessage, OnAbstractStateReceived);
        stateHandlerRegistered = true;
        if (!disconnectHandlerRegistered)
        {
            network.OnClientDisconnectCallback += OnNetworkClientDisconnected;
            disconnectHandlerRegistered = true;
        }
    }

    private void UnregisterNetworkHandler()
    {
        var network = NetworkManager.Singleton;
        if (stateHandlerRegistered && network != null)
            network.CustomMessagingManager.UnregisterNamedMessageHandler(StateMessage);
        if (disconnectHandlerRegistered && network != null)
            network.OnClientDisconnectCallback -= OnNetworkClientDisconnected;
        stateHandlerRegistered = false;
        disconnectHandlerRegistered = false;
    }

    private void OnNetworkClientDisconnected(ulong clientId)
    {
        if (clientId != stateSenderClientId) return;
        stateSenderClientId = ulong.MaxValue;
        SetSnapshot(FeedbackState.SignalUnavailable, 0f, false);
    }

    private void SendAbstractStateToHost()
    {
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsListening || !network.IsClient || network.IsServer) return;
        using var writer = new FastBufferWriter(6, Allocator.Temp);
        writer.WriteValueSafe((byte)CurrentState);
        writer.WriteValueSafe(CurrentSynchronyScore);
        writer.WriteValueSafe(HasValidSignals);
        network.CustomMessagingManager.SendNamedMessage(StateMessage, NetworkManager.ServerClientId, writer);
    }

    private void OnAbstractStateReceived(ulong sender, FastBufferReader reader)
    {
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsServer || sender == network.LocalClientId
            || !network.ConnectedClients.ContainsKey(sender)) return;
        reader.ReadValueSafe(out byte stateValue);
        reader.ReadValueSafe(out float score);
        reader.ReadValueSafe(out bool valid);
        if (!Enum.IsDefined(typeof(FeedbackState), stateValue) || !IsFinite(score)) return;
        stateSenderClientId = sender;
        var state = (FeedbackState)stateValue;
        SetSnapshot(state, Mathf.Clamp(score, -1f, 1f), valid);
    }

    private string BuildParticipantStatus(ParticipantSlot slot, string label)
    {
        var stream = GetStream(slot);
        double age = double.IsNegativeInfinity(stream.LastSampleTimestamp)
            ? double.PositiveInfinity
            : Time.realtimeSinceStartupAsDouble - stream.LastSampleTimestamp;
        string connection = stream.BridgeConnected ? stream.BridgeStatus : "未連線";
        string signal = stream.LastQualityGood && age <= 10d ? "訊號正常" : "訊號不足";
        string clock = stream.ClockSynchronized
            ? $"校時 ±{stream.ClockUncertaintyMilliseconds:F0} ms"
            : IsFinite(stream.ClockUncertaintyMilliseconds)
                ? $"校時誤差過大 ±{stream.ClockUncertaintyMilliseconds:F0} ms"
                : "尚未校時";
        string lastPacket = double.IsInfinity(age) ? "無封包" : $"{Mathf.Max(0f, (float)age):F1}s 前";
        return $"參與者 {label}：{connection}｜{signal}｜{clock}｜{lastPacket}";
    }

    private static string StateName(FeedbackState state) => state switch
    {
        FeedbackState.Stopped => "已停止",
        FeedbackState.WaitingForSensor => "等待兩條感測資料",
        FeedbackState.WaitingForClock => "等待手機校時",
        FeedbackState.SignalUnavailable => "訊號不足或逾時",
        FeedbackState.FeedbackDisabled => "回饋停用（仍可記錄）",
        FeedbackState.Developing => "同步分析中",
        FeedbackState.Synchronized => "共鳴達標",
        _ => "等待中"
    };

    private static bool IsDesktopGuiPlatform()
    {
        return Application.isEditor
            || Application.platform == RuntimePlatform.WindowsPlayer
            || Application.platform == RuntimePlatform.OSXPlayer
            || Application.platform == RuntimePlatform.LinuxPlayer;
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
