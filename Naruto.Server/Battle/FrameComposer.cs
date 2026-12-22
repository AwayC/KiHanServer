using KiHan.Logic;
using KiHan.Network.Battle;

namespace Naruto.Server.Battle;

/// <summary>
/// 确认帧合成 (纯逻辑，不依赖网络与真实时间，时间由调用方传入，便于单测)：
/// - 帧 N 在全部在线玩家的 N 帧输入到齐时立即确认；
/// - 从帧 N 的第一份输入到达起计时，超过 WaitTimeoutMs 仍缺的玩家复制其上一帧确认输入填充 (帧 1 前视为无输入)，计入该玩家的填充数；
/// - 接受的输入帧号窗口为 [已确认 + 1, 已确认 + MaxLead]；已确认帧的迟到输入丢弃；同一帧重复输入以第一次为准；
/// - 摇杆取值非法或帧号超出窗口的包计为非法 (整包丢弃)；
/// - 确认帧数达到 MaxFrames 后不再确认。
/// 非线程安全：只在战斗网络线程上调用
/// </summary>
public sealed class FrameComposer
{
    public enum InputResult
    {
        /// <summary>至少一帧为新输入</summary>
        Accepted,
        /// <summary>全部为迟到或重复输入 (冗余重发的正常情况)</summary>
        Redundant,
        /// <summary>非法：摇杆取值非法或帧号超出窗口 (整包丢弃)</summary>
        Illegal,
    }

    private readonly int _playerCount;
    private readonly int _capacity;
    private readonly int _mask;

    // 每玩家输入环形缓冲：按帧号取模，_tag 记录该槽位对应的帧号 (0 为空)
    private readonly uint[][] _tag;
    private readonly byte[][] _joystick;
    private readonly byte[][] _buttons;

    // 帧的第一份输入到达时间 (按帧号取模)
    private readonly uint[] _arrivalTag;
    private readonly long[] _arrivalMs;

    // 每玩家已连续收到的最大输入帧号
    private readonly uint[] _contiguous;

    // 每玩家上一帧确认输入 (填充用)
    private readonly byte[] _lastJoystick;
    private readonly byte[] _lastButtons;

    private readonly byte[] _frameBuffer;

    public int PlayerCount => _playerCount;
    public int MaxLead { get; }
    public int WaitTimeoutMs { get; }
    public uint MaxFrames { get; }

    /// <summary>已确认的最后一帧 (0 为尚无)</summary>
    public uint Confirmed { get; private set; }

    /// <summary>是否已达到整场帧上限</summary>
    public bool ReachedLimit => Confirmed >= MaxFrames;

    /// <summary>在线状态 (只有在线玩家参与「到齐」判定；构造时全部在线)</summary>
    public bool[] Online { get; }

    // ---- 统计 ----
    public int[] Fills { get; }
    public int[] LateInputs { get; }
    public int[] DuplicateInputs { get; }
    public int[] IllegalPackets { get; }

    /// <summary>超时合成的帧数 (至少一名玩家被填充)</summary>
    public int TimeoutFrames { get; private set; }

    public FrameComposer(int playerCount, int maxLead, int waitTimeoutMs, uint maxFrames)
    {
        if (playerCount < 1 || playerCount > BattleNetConfig.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(playerCount));
        if (maxLead < 1) throw new ArgumentOutOfRangeException(nameof(maxLead));
        _playerCount = playerCount;
        MaxLead = maxLead;
        WaitTimeoutMs = Math.Max(0, waitTimeoutMs);
        MaxFrames = maxFrames;

        int cap = 16;
        while (cap < maxLead + 2) cap <<= 1;
        _capacity = cap;
        _mask = cap - 1;

        _tag = new uint[playerCount][];
        _joystick = new byte[playerCount][];
        _buttons = new byte[playerCount][];
        for (int p = 0; p < playerCount; p++)
        {
            _tag[p] = new uint[cap];
            _joystick[p] = new byte[cap];
            _buttons[p] = new byte[cap];
        }
        _arrivalTag = new uint[cap];
        _arrivalMs = new long[cap];
        _contiguous = new uint[playerCount];
        _lastJoystick = new byte[playerCount];
        _lastButtons = new byte[playerCount];
        for (int p = 0; p < playerCount; p++) _lastJoystick[p] = JoystickDir.None;
        _frameBuffer = new byte[playerCount * 2];

        Online = new bool[playerCount];
        for (int p = 0; p < playerCount; p++) Online[p] = true;
        Fills = new int[playerCount];
        LateInputs = new int[playerCount];
        DuplicateInputs = new int[playerCount];
        IllegalPackets = new int[playerCount];
    }

    /// <summary>
    /// 服务器已连续收到该玩家输入的最大帧号 (2005 inputAck)：已确认帧之前的输入不再需要 (被填充越过的也算)
    /// </summary>
    public uint InputAckOf(int playerIndex)
    {
        return Math.Max(_contiguous[playerIndex], Confirmed);
    }

    /// <summary>
    /// 收到一个 2004 (已通过格式解码)
    /// </summary>
    public InputResult OnInput(int playerIndex, InputPacket packet, long nowMs)
    {
        // 先整包校验：帧号窗口与摇杆取值
        uint windowEnd = Confirmed + (uint)MaxLead;
        if (packet.LastFrame > windowEnd)
        {
            IllegalPackets[playerIndex]++;
            return InputResult.Illegal;
        }
        for (int i = 0; i < packet.Count; i++)
        {
            if (!InputPacket.IsValidJoystick(packet.Joysticks[i]))
            {
                IllegalPackets[playerIndex]++;
                return InputResult.Illegal;
            }
        }

        bool fresh = false;
        uint[] tags = _tag[playerIndex];
        for (int i = 0; i < packet.Count; i++)
        {
            uint frame = packet.FirstFrame + (uint)i;
            if (frame <= Confirmed)
            {
                LateInputs[playerIndex]++;
                continue;
            }
            int slot = (int)(frame & (uint)_mask);
            if (tags[slot] == frame)
            {
                DuplicateInputs[playerIndex]++;
                continue;
            }
            tags[slot] = frame;
            _joystick[playerIndex][slot] = packet.Joysticks[i];
            _buttons[playerIndex][slot] = (byte)packet.Buttons[i];
            if (_arrivalTag[slot] != frame)
            {
                _arrivalTag[slot] = frame;
                _arrivalMs[slot] = nowMs;
            }
            fresh = true;
        }

        // 推进该玩家的连续帧号
        uint c = Math.Max(_contiguous[playerIndex], Confirmed);
        while (tags[(int)((c + 1) & (uint)_mask)] == c + 1) c++;
        _contiguous[playerIndex] = c;

        return fresh ? InputResult.Accepted : InputResult.Redundant;
    }

    /// <summary>
    /// 合成所有可确认的帧：每确认一帧调用 onFrame(帧号, 输入字节 [game_id 1..PlayerCount 的摇杆, 按键]，只在回调期间有效, 被填充的玩家位掩码)。
    /// 返回本次确认的帧数
    /// </summary>
    public int Compose(long nowMs, Action<uint, byte[], int> onFrame)
    {
        int confirmed = 0;
        while (Confirmed < MaxFrames)
        {
            uint frame = Confirmed + 1;
            int slot = (int)(frame & (uint)_mask);
            int missingMask = 0;
            bool anyOnline = false;
            for (int p = 0; p < _playerCount; p++)
            {
                if (!Online[p]) continue;
                anyOnline = true;
                if (_tag[p][slot] != frame) missingMask |= 1 << p;
            }
            if (!anyOnline) break;

            if (missingMask != 0)
            {
                // 计时从该帧第一份输入到达开始；还没有任何输入时继续等
                if (_arrivalTag[slot] != frame) break;
                if (nowMs - _arrivalMs[slot] < WaitTimeoutMs) break;
            }

            int filledMask = 0;
            for (int p = 0; p < _playerCount; p++)
            {
                if (_tag[p][slot] == frame)
                {
                    _lastJoystick[p] = _joystick[p][slot];
                    _lastButtons[p] = _buttons[p][slot];
                }
                else
                {
                    // 缺失 (超时或离线)：复制上一帧确认输入
                    filledMask |= 1 << p;
                    if (Online[p]) Fills[p]++;
                }
                _frameBuffer[p * 2] = _lastJoystick[p];
                _frameBuffer[p * 2 + 1] = _lastButtons[p];
            }
            if ((filledMask & OnlineMask()) != 0) TimeoutFrames++;

            Confirmed = frame;
            confirmed++;
            for (int p = 0; p < _playerCount; p++)
            {
                if (_contiguous[p] < Confirmed) _contiguous[p] = Confirmed;
            }
            onFrame(frame, _frameBuffer, filledMask);
        }
        return confirmed;
    }

    /// <summary>
    /// 下一帧还要等多久才会超时 (毫秒)：用于观测；没有在等返回 -1
    /// </summary>
    public long PendingWaitMs(long nowMs)
    {
        uint frame = Confirmed + 1;
        int slot = (int)(frame & (uint)_mask);
        if (_arrivalTag[slot] != frame) return -1;
        return Math.Max(0, WaitTimeoutMs - (nowMs - _arrivalMs[slot]));
    }

    private int OnlineMask()
    {
        int mask = 0;
        for (int p = 0; p < _playerCount; p++)
        {
            if (Online[p]) mask |= 1 << p;
        }
        return mask;
    }
}
