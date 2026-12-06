// DogClient.cs —— 菜鱼狗 Unity 数字孪生客户端
//
// 用法：
//   1. 把本脚本挂到场景里任意 GameObject 上，填好 deviceHost（串口日志里那行
//      "control page: http://192.168.x.x/" 的 IP）。
//   2. 把 4 条腿的根 Transform 按 左前、右前、左后、右后 的顺序拖进 legRoots。
//   3. 运行时它会连 ws://<ip>/ws，订阅姿态遥测，并在 Update 里做插值与事件。
//
// 平台：Windows / macOS / Android / iOS（IL2CPP）可用；
//      WebGL 不支持 System.Net.WebSockets，需换成 NativeWebSocket 等插件，
//      只需替换本文件里的传输层，Telemetry 结构与回调保持不变。
//
// 对应固件改动见同目录 README.md（新增 {"type":"telemetry"} 订阅与快照推送）。

using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

[Serializable]
public class DogLamp
{
    public bool on;
    public int mode;        // 0 关 1 常亮 2 呼吸 3 彩虹 4 流水 5 闪光
    public int brightness;  // 5-100
    public int speed;       // 百分比
    public int r;
    public int g;
    public int b;
}

[Serializable]
public class DogTelemetry
{
    public string type;
    public long t;          // 设备开机毫秒数
    public string state;    // idle/connecting/listening/speaking/...
    public bool voice;      // VAD
    public string emotion;  // neutral/happy/sleepy/...
    public string action;
    public bool busy;
    public string drive;    // none/forward/backward/left/right
    public int speed;       // 动作速度百分比
    public int[] legs;      // 左前、右前、左后、右后（逻辑角 0-180，90 = 中立）
    public int[] trims;     // 每条腿的微调 ±20
    public DogLamp lamp;
}

public class DogClient : MonoBehaviour
{
    [Header("连接")]
    [Tooltip("设备 IP，串口日志里 control page 那行的地址")]
    public string deviceHost = "192.168.1.23";
    public int port = 80;
    [Range(1, 30)] public int telemetryHz = 20;
    public bool autoReconnect = true;

    [Tooltip("勾上则完全不连设备，改由 DogSimulator 注入假数据（没有硬件时用它先看效果）")]
    public bool offlineSimulation;

    [Header("腿（顺序：左前、右前、左后、右后）")]
    public Transform[] legRoots = new Transform[4];
    [Tooltip("摆动轴，按**车体空间**理解，通常就是 Vector3.right（横向轴）。" +
             "换成自己美术模型后不用管髋关节的本地轴朝向，脚本会自动换算。")]
    public Vector3 legRotationAxis = Vector3.right;
    /// <summary>
    /// 【已废弃】代码不再读取它，只保留字段以免破坏旧场景的序列化数据。
    /// 以前用它给右腿取反，结果坐下/睡觉时右腿方向反了（左前伸、右后摆）。
    /// </summary>
    [HideInInspector] public float rightMirrorSign = 1f;
    [Tooltip("角度插值系数，1 = 不插值")]
    [Range(0.05f, 1f)] public float legSmoothing = 0.35f;

    [Header("身体（可选）")]
    public Transform body;
    [Tooltip("0 = 关闭。>0 用前后腿角度差粗略外推身体俯仰，只是\"看起来像\"，需自己调")]
    [Range(0f, 0.05f)] public float bodyTiltGain = 0f;
    [Range(0.02f, 1f)] public float bodySmoothing = 0.2f;

    [Header("灯带（可选）")]
    public Renderer[] stripRenderers;
    public string emissionColorProperty = "_EmissionColor";
    public float emissionIntensity = 2f;

    [Header("调试")]
    [Tooltip("WASD/方向键直接发 drive，方便没有 UI 时验证")]
    public bool enableKeyboardDebug;
    public bool logMessages;

    // ---- 事件 ----
    /// <summary>每收到一帧快照（主线程回调）。</summary>
    public event Action<DogTelemetry> TelemetryReceived;
    /// <summary>action 字段发生变化。</summary>
    public event Action<string> ActionChanged;
    /// <summary>emotion 字段发生变化。</summary>
    public event Action<string> EmotionChanged;
    /// <summary>连接状态文字变化。</summary>
    public event Action<string> StatusChanged;

    public DogTelemetry Latest { get; private set; }
    public string Status { get; private set; } = "未连接";
    public bool Connected => _ws != null && _ws.State == WebSocketState.Open;

    // 状态文字是网络线程写的，这里暂存一下，主线程 Update 再落到 Status 并发事件，
    // 避免在后台线程触发 Unity API。
    volatile string _statusPending;

    ClientWebSocket _ws;
    CancellationTokenSource _cts;
    readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();
    readonly ConcurrentQueue<string> _outbox = new ConcurrentQueue<string>();
    SemaphoreSlim _sendGate;

    readonly float[] _legCurrent = new float[4];
    readonly float[] _legTarget = new float[4];
    readonly float[] _legLogical = new float[4];
    bool _legsInitialized;
    string _lastAction;
    string _lastEmotion;
    float _bodyPitch, _bodyRoll;

    // 美术模型自带的静止姿态与换算后的本地摆动轴（见 CaptureRestPose）
    readonly Quaternion[] _restRot =
    {
        Quaternion.identity, Quaternion.identity, Quaternion.identity, Quaternion.identity,
    };
    readonly Vector3[] _legAxisLocal =
    {
        Vector3.right, Vector3.right, Vector3.right, Vector3.right,
    };
    bool _restCaptured;

    // ------------------------------------------------------------------ 生命周期

    /// <summary>
    /// 读上次连过的 IP。必须放在 Awake：OnEnable 里就会开始连接，
    /// 如果等到别处（比如控制面板的 Awake）才改 deviceHost，首发连接已经用旧 IP 发出去了。
    /// </summary>
    void Awake()
    {
        // 局域网设备绝对不能走系统代理：
        // 很多人开着加速器/VPN（系统代理 127.0.0.1:7890），WebSocket 会去连代理，
        // 表现为"点了连接一直卡在连接中"，既连不上也不报错。
        try { System.Net.WebRequest.DefaultWebProxy = null; } catch { }

        const string key = "dog.twin.host";
        if (PlayerPrefs.HasKey(key))
        {
            string saved = PlayerPrefs.GetString(key, "");
            if (!string.IsNullOrEmpty(saved)) deviceHost = saved;
        }
    }

    void Start()
    {
        // 腿的引用可能在编辑期才赋值，这里兜底记录一次静止姿态
        if (!_restCaptured) CaptureRestPose();
    }

    // ------------------------------------------------------------------ 生命周期

    void OnEnable()
    {
        if (offlineSimulation)
        {
            SetStatus("离线模拟（未连设备）");
            return;
        }
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectionLoop(_cts.Token));
    }

    void OnDisable()
    {
        try { _cts?.Cancel(); } catch { }
        try { _ws?.Abort(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _ws = null;
        if (!offlineSimulation) SetStatus("未连接");
    }

    void Update()
    {
        var pending = _statusPending;
        if (pending != null)
        {
            _statusPending = null;
            Status = pending;
            StatusChanged?.Invoke(pending);
        }

        // 每帧最多消费若干条，避免一次网络突发把帧率打崩
        int budget = 8;
        while (budget-- > 0 && _inbox.TryDequeue(out string json))
        {
            HandleMessage(json);
        }

        ApplyLegs();
        ApplyBody();

        // 键盘只用于"遥控真狗"；离线模拟时由 DogSimulator 自己处理按键
        if (enableKeyboardDebug && Connected) HandleDebugKeys();
    }

    // ------------------------------------------------------------------ 收消息

    void HandleMessage(string json)
    {
        if (logMessages) Debug.Log("[caiyu] " + json);

        // 延迟探测的应答要先处理（它在 telemetry 过滤之前，否则会被丢掉）
        if (json.IndexOf("\"pong\"", StringComparison.Ordinal) >= 0)
        {
            HandlePong();
            return;
        }

        // 快速过滤：只有 telemetry 需要逐帧解析
        if (json.IndexOf("\"telemetry\"", StringComparison.Ordinal) < 0) return;

        DogTelemetry t;
        try { t = JsonUtility.FromJson<DogTelemetry>(json); }
        catch (Exception e) { Debug.LogWarning("[caiyu] 解析失败: " + e.Message); return; }
        if (t == null || t.type != "telemetry") return;

        ApplyTelemetry(t);
    }

    /// <summary>
    /// 离线模拟入口：DogSimulator 直接塞一帧假数据进来，跳过 JSON 序列化，
    /// 后面走的完全是和真机一样的通路（腿、身体、灯光、事件）。
    /// </summary>
    public void InjectTelemetry(DogTelemetry t)
    {
        if (t == null) return;
        if (string.IsNullOrEmpty(t.type)) t.type = "telemetry";
        ApplyTelemetry(t);
    }

    void ApplyTelemetry(DogTelemetry t)
    {
        Latest = t;

        if (t.action != _lastAction)
        {
            _lastAction = t.action;
            ActionChanged?.Invoke(t.action);
        }
        if (t.emotion != _lastEmotion)
        {
            _lastEmotion = t.emotion;
            EmotionChanged?.Invoke(t.emotion);
        }

        for (int i = 0; i < 4; ++i)
        {
            _legTarget[i] = TargetDegrees(t, i);
            _legLogical[i] = LogicalDegrees(t, i);
        }
        _legsInitialized = true;

        ApplyLamp(t.lamp);
        TelemetryReceived?.Invoke(t);
    }

    /// <summary>
    /// 逻辑角偏差 φ = (角度 + 微调) - 90，未经左右镜像。
    /// 正 = 腿向前摆，0 = 竖直，±90 = 水平。身体求解器（DogBodySolver）用它算足端。
    /// </summary>
    float LogicalDegrees(DogTelemetry t, int index)
    {
        int raw = (t.legs != null && t.legs.Length > index) ? t.legs[index] : 90;
        int trim = (t.trims != null && t.trims.Length > index) ? t.trims[index] : 0;
        return raw + trim - 90f;
    }

    /// <summary>
    /// 把设备逻辑角换算成 Unity 里绕髋部横轴的旋转角。
    ///
    /// 设备推的 legs 是**逻辑角**（舵机镜像之前的值），左右两侧本来就对称；
    /// Unity 里四条腿都绕同一根世界右轴转，所以"旋转角 = 逻辑偏差角"，**不再分左右取反**。
    ///
    /// 早期版本这里乘了 rightMirrorSign（默认 -1），导致坐下/睡觉时右腿往反方向摆
    /// （左前腿前伸、右前腿后摆）。那个开关已废弃，见下面被标记为 Obsolete 的字段。
    /// </summary>
    float TargetDegrees(DogTelemetry t, int index) => LogicalDegrees(t, index);

    /// <summary>第 index 条腿的逻辑角偏差（度），顺序 LF, RF, LB, RB。</summary>
    public float LogicalDeg(int index) => (index >= 0 && index < 4) ? _legLogical[index] : 0f;

    // ------------------------------------------------------------------ 表现

    void ApplyLegs()
    {
        if (!_legsInitialized) return;
        if (!_restCaptured) CaptureRestPose();

        for (int i = 0; i < 4 && i < legRoots.Length; ++i)
        {
            if (legRoots[i] == null) continue;
            _legCurrent[i] = Mathf.LerpAngle(_legCurrent[i], _legTarget[i], legSmoothing);
            // 先套用美术模型自带的静止姿态，再叠加上角度偏差
            legRoots[i].localRotation = _restRot[i] * Quaternion.AngleAxis(_legCurrent[i], _legAxisLocal[i]);
        }
    }

    /// <summary>
    /// 记录每条腿"静止姿态（角度 90°）"的 localRotation，以及摆动轴在该骨骼本地空间里的方向。
    /// 换成自己做的模型后，只要腿在 90° 时是竖直的，就不必让髋关节的轴向和 Unity 世界轴一致 —— 这里会自动换算。
    /// 换了模型/改了层级后手动调一次（或让 DogRigBaker 帮你调）。
    /// </summary>
    public void CaptureRestPose()
    {
        for (int i = 0; i < 4; ++i)
        {
            Transform leg = (legRoots != null && i < legRoots.Length) ? legRoots[i] : null;
            if (leg == null)
            {
                _restRot[i] = Quaternion.identity;
                _legAxisLocal[i] = legRotationAxis;
                continue;
            }

            _restRot[i] = leg.localRotation;

            // legRotationAxis 按车体空间理解 → 转到骨骼父级空间 → 再转到骨骼本地空间
            Vector3 axisParent = leg.parent != null
                ? leg.parent.InverseTransformDirection(transform.TransformDirection(legRotationAxis))
                : legRotationAxis;

            Vector3 axisLocal = Quaternion.Inverse(_restRot[i]) * axisParent;
            _legAxisLocal[i] = axisLocal.sqrMagnitude < 1e-6f ? legRotationAxis : axisLocal.normalized;
        }

        _restCaptured = true;
    }

    [ContextMenu("重新记录腿部静止姿态")]
    void CaptureRestPoseFromMenu() => CaptureRestPose();

    void ApplyBody()
    {
        if (body == null || Latest == null || bodyTiltGain <= 0f) return;

        float front = (Raw(0) + Raw(1)) * 0.5f;
        float back = (Raw(2) + Raw(3)) * 0.5f;
        float left = (Raw(0) + Raw(2)) * 0.5f;
        float right = (Raw(1) + Raw(3)) * 0.5f;

        float pitchTarget = (back - front) * bodyTiltGain;
        float rollTarget = (left - right) * bodyTiltGain;

        _bodyPitch = Mathf.Lerp(_bodyPitch, pitchTarget, bodySmoothing);
        _bodyRoll = Mathf.Lerp(_bodyRoll, rollTarget, bodySmoothing);
        body.localRotation = Quaternion.Euler(_bodyPitch, 0f, _bodyRoll);
    }

    float Raw(int index)
    {
        if (Latest?.legs == null || Latest.legs.Length <= index) return 90f;
        return Latest.legs[index];
    }

    void ApplyLamp(DogLamp lamp)
    {
        if (lamp == null || stripRenderers == null) return;

        float scale = lamp.on ? Mathf.Clamp01(lamp.brightness / 100f) : 0f;
        var color = new Color(lamp.r / 255f, lamp.g / 255f, lamp.b / 255f) * (scale * emissionIntensity);

        var block = new MaterialPropertyBlock();
        foreach (var r in stripRenderers)
        {
            if (r == null) continue;
            r.GetPropertyBlock(block);
            block.SetColor(emissionColorProperty, color);
            r.SetPropertyBlock(block);
        }
    }

    void HandleDebugKeys()
    {
        if (Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.UpArrow)) SendDrive("forward");
        if (Input.GetKeyUp(KeyCode.W) || Input.GetKeyUp(KeyCode.UpArrow)) SendDrive("none");
        if (Input.GetKeyDown(KeyCode.S) || Input.GetKeyDown(KeyCode.DownArrow)) SendDrive("backward");
        if (Input.GetKeyUp(KeyCode.S) || Input.GetKeyUp(KeyCode.DownArrow)) SendDrive("none");
        if (Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.LeftArrow)) SendDrive("left");
        if (Input.GetKeyUp(KeyCode.A) || Input.GetKeyUp(KeyCode.LeftArrow)) SendDrive("none");
        if (Input.GetKeyDown(KeyCode.D) || Input.GetKeyDown(KeyCode.RightArrow)) SendDrive("right");
        if (Input.GetKeyUp(KeyCode.D) || Input.GetKeyUp(KeyCode.RightArrow)) SendDrive("none");
        if (Input.GetKeyDown(KeyCode.Space)) ToggleChat();
    }

    // ------------------------------------------------------------------ 发送 API

    public void SendAction(string action) => SendJson($"{{\"type\":\"action\",\"action\":{Quote(action)}}}");

    public void SendDrive(string dir) => SendJson($"{{\"type\":\"drive\",\"dir\":{Quote(dir)}}}");

    public void SendEmotion(string emotion) => SendJson($"{{\"type\":\"emotion\",\"emotion\":{Quote(emotion)}}}");

    public void SendSpeed(int percent) => SendJson($"{{\"type\":\"speed\",\"value\":{Mathf.Clamp(percent, 50, 200)}}}");

    public void ToggleChat() => SendJson("{\"type\":\"chat\",\"action\":\"toggle\"}");

    /// <summary>
    /// 灯带指令。action：on / off / breathe / rainbow / flow / flash / brightness / speed / query。
    ///
    /// ⚠ 固件里 brightness 和 speed 读的是 **"value"** 字段（caiyu_web_server.cc:511/513），
    /// 不是 "brightness"。这里两个都发，兼容以后的改名。
    /// </summary>
    public void SendLamp(string action, int r = 255, int g = 255, int b = 255, int value = 80)
        => SendJson($"{{\"type\":\"lamp\",\"action\":{Quote(action)},\"r\":{r},\"g\":{g},\"b\":{b},\"value\":{value},\"brightness\":{value}}}");

    public void SubscribeTelemetry(int hz)
        => SendJson($"{{\"type\":\"telemetry\",\"hz\":{Mathf.Clamp(hz, 1, 30)}}}");

    public void UnsubscribeTelemetry() => SendJson("{\"type\":\"telemetry\",\"enable\":false}");

    /// <summary>只取一帧，不订阅。</summary>
    public void RequestSnapshot() => SendJson("{\"type\":\"snapshot\"}");

    static string Quote(string s) => "\"" + (s ?? string.Empty).Replace("\"", string.Empty) + "\"";

    void SendJson(string json)
    {
        // 没连接（或处于离线模拟）时直接丢弃：
        // 否则 _outbox 只进不出，越点越涨，还会让人误以为指令发不出去是"卡了"
        if (offlineSimulation || !Connected) return;
        _outbox.Enqueue(json);
    }

    // ------------------------------------------------------------------ 延迟探测（ping/pong）

    /// <summary>最近一次往返时延（毫秒）。单向延迟通常按 RTT/2 估算。</summary>
    public float LastRttMs { get; private set; }

    /// <summary>全部样本的平均往返时延（毫秒）。</summary>
    public float AvgRttMs { get; private set; }

    /// <summary>收到 pong 时触发，参数是这一次的 RTT（毫秒）。</summary>
    public event Action<float> RttMeasured;

    long _pingSentMs;
    double _rttSum;
    int _rttCount;

    /// <summary>
    /// 发一个 ping。固件原样回传 "t"（见 caiyu_web_server.cc 的 ping 分支），
    /// 所以往返时延可以用本地单调时钟直接算，不需要两边对时。
    /// </summary>
    public void SendPing()
    {
        _pingSentMs = NowMs();
        SendJson($"{{\"type\":\"ping\",\"t\":{_pingSentMs}}}");
    }

    void HandlePong()
    {
        long now = NowMs();
        float rtt = Mathf.Max(0f, (float)(now - _pingSentMs));
        LastRttMs = rtt;

        _rttSum += rtt;
        _rttCount++;
        AvgRttMs = (float)(_rttSum / _rttCount);

        RttMeasured?.Invoke(rtt);
    }

    /// <summary>单调毫秒时钟（不受帧率和系统时间调整影响）</summary>
    static long NowMs() => (long)(Time.realtimeSinceStartupAsDouble * 1000.0);

    /// <summary>
    /// 改完 <see cref="deviceHost"/> 或 <see cref="offlineSimulation"/> 之后调用，
    /// 按新参数重新建连（走的是 Unity 的 OnDisable → OnEnable，最稳）。
    /// 打包成 exe 后，界面上换 IP 靠的就是它。
    /// </summary>
    public void Reconnect()
    {
        if (!enabled) return;
        enabled = false;
        enabled = true;
    }


    /// <summary>
    /// 把连接过程写进 persistentDataPath/conn.log，方便远程排查（玩家看不到控制台）。
    /// </summary>
    static void LogConn(string msg)
    {
        try
        {
            string path = System.IO.Path.Combine(Application.persistentDataPath, "conn.log");
            System.IO.File.AppendAllText(path, System.DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + "\n");
        }
        catch { }
    }

    void SetStatus(string s)
    {
        if ((_statusPending ?? Status) == s) return;
        _statusPending = s;
    }

    // ------------------------------------------------------------------ 网络

    async Task ConnectionLoop(CancellationToken token)
    {
        int backoffMs = 500;

        while (!token.IsCancellationRequested)
        {
            var ws = new ClientWebSocket();
            try { ws.Options.Proxy = null; } catch { }   // 不走系统代理
            _ws = ws;
            _sendGate = new SemaphoreSlim(1, 1);
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);

            try
            {
                SetStatus("连接中 " + deviceHost);
                LogConn("尝试 ws://" + deviceHost + ":" + port + "/ws");
                await ws.ConnectAsync(new Uri($"ws://{deviceHost}:{port}/ws"), token);
                SetStatus("已连接");
                LogConn("连接成功");
                backoffMs = 500;

                // 一上来就订阅，并把本地缓存清掉，避免用旧位形插值
                _legsInitialized = false;
                SubscribeTelemetry(telemetryHz);

                Task sendTask = Task.Run(() => SendLoop(ws, connCts.Token));
                await ReceiveLoop(ws, connCts.Token);

                connCts.Cancel();
                try { await sendTask; } catch { /* 关连接时正常 */ }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                SetStatus("连接异常: " + e.Message);
                LogConn("异常: " + e.GetType().Name + " | " + e.Message);
            }
            finally
            {
                try { ws.Dispose(); } catch { }
                _ws = null;
            }

            if (!autoReconnect) break;

            try { await Task.Delay(backoffMs, token); }
            catch { break; }
            backoffMs = Mathf.Min(backoffMs * 2, 8000);
        }

        SetStatus("已断开");
    }

    async Task ReceiveLoop(ClientWebSocket ws, CancellationToken token)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder(4096);

        while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            sb.Clear();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    SetStatus("设备关闭连接");
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text) continue;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
            while (!result.EndOfMessage);

            if (sb.Length > 0) _inbox.Enqueue(sb.ToString());
        }
    }

    async Task SendLoop(ClientWebSocket ws, CancellationToken token)
    {
        while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            if (!_outbox.TryDequeue(out string message))
            {
                try { await Task.Delay(10, token); } catch { return; }
                continue;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(message);
            await _sendGate.WaitAsync(token);
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
            }
            finally
            {
                _sendGate.Release();
            }
        }
    }
}
