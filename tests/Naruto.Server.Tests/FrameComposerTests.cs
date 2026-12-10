using KiHan.Logic;
using KiHan.Network.Battle;
using Naruto.Server.Battle;

/// <summary>
/// FrameComposer：输入到齐即确认、超时填充、重复 / 迟到 / 越界 / 非法摇杆、inputAck、离线玩家、帧上限
/// </summary>
public static class FrameComposerTests
{
    private static int _failed;
    private static int _passed;

    public static int Main()
    {
        Run("两人输入到齐立即确认", BothInputsConfirmImmediately);
        Run("缺一人输入：超时前不确认，超时后复制上一帧输入填充", TimeoutFillsWithPreviousInput);
        Run("第一帧缺失时按无输入 (255, 0) 填充", FirstFrameFillIsNoInput);
        Run("计时从该帧第一份输入到达起算", TimerStartsAtFirstArrival);
        Run("同一帧重复输入以第一次为准", DuplicateKeepsFirst);
        Run("已确认帧的迟到输入丢弃", LateInputDropped);
        Run("冗余窗口 (重发已确认 + 新帧) 只取新帧", RedundantWindow);
        Run("帧号超出 MaxLead 窗口为非法包 (整包丢弃)", BeyondLeadIllegal);
        Run("非法摇杆为非法包 (整包丢弃)", InvalidJoystickIllegal);
        Run("inputAck = max(连续收到, 已确认)", InputAckContiguousOrConfirmed);
        Run("离线玩家不参与到齐判定", OfflinePlayerNotWaited);
        Run("没有任何在线玩家时不确认", NoOnlinePlayers);
        Run("达到 MaxFrames 后不再确认", StopsAtMaxFrames);
        Run("环形缓冲回绕后仍正确", RingWrapAround);
        Console.WriteLine($"FrameComposer: {_passed} 通过，{_failed} 失败");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------- 用例 ----------------

    private static void BothInputsConfirmImmediately()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        Eq(FrameComposer.InputResult.Accepted, c.OnInput(0, Pkt(0, 1, (1, ButtonMask.Attack)), 0), "p1 accepted");
        Eq(0, Compose(c, 0, frames), "p1 alone not confirmed");
        c.OnInput(1, Pkt(0, 1, (2, ButtonMask.None)), 5);
        Eq(1, Compose(c, 5, frames), "confirmed");
        Eq(1u, c.Confirmed, "confirmed frame");
        Eq("01-01-02-00", Hex(frames[0].Item2), "inputs in game_id order");
        Eq(0, frames[0].Item3, "nothing filled");
    }

    private static void TimeoutFillsWithPreviousInput()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (3, ButtonMask.Skill1)), 0);
        c.OnInput(1, Pkt(0, 1, (4, ButtonMask.Attack)), 0);
        Compose(c, 0, frames);
        // 帧 2 只有 p1
        c.OnInput(0, Pkt(1, 2, (5, ButtonMask.None)), 100);
        Eq(0, Compose(c, 299, frames), "before timeout");
        Eq(1, Compose(c, 300, frames), "after timeout");
        Eq("05-00-04-01", Hex(frames[1].Item2), "p2 filled with frame 1 input");
        Eq(2, frames[1].Item3, "filled mask = p2");
        Eq(1, c.Fills[1], "p2 fill count");
        Eq(0, c.Fills[0], "p1 fill count");
        Eq(1, c.TimeoutFrames, "timeout frames");
    }

    private static void FirstFrameFillIsNoInput()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (6, ButtonMask.Attack)), 0);
        Eq(1, Compose(c, 200, frames), "timeout");
        Eq($"06-01-{JoystickDir.None:x2}-00", Hex(frames[0].Item2), "p2 = no input");
    }

    private static void TimerStartsAtFirstArrival()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        // 帧 1 两人到齐；帧 2 的第一份输入在 t=50 到达 (此时帧 1 已确认)
        c.OnInput(0, Pkt(0, 1, (0, 0)), 0);
        c.OnInput(1, Pkt(0, 1, (0, 0)), 0);
        Compose(c, 0, frames);
        c.OnInput(1, Pkt(1, 2, (0, 0)), 50);
        Eq(0, Compose(c, 249, frames), "199ms after arrival");
        Eq(1, Compose(c, 250, frames), "200ms after arrival");
        // 帧 3 的输入在帧 2 等待期间就已到达 (t=60)：帧 2 确认后立即可以超时
        var c2 = New();
        c2.OnInput(0, Pkt(0, 1, (0, 0)), 0);
        c2.OnInput(0, Pkt(0, 2, (0, 0)), 60);
        Eq(2, Compose(c2, 260, frames), "frames 1 and 2 both timed out");
    }

    private static void DuplicateKeepsFirst()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (1, ButtonMask.Attack)), 0);
        Eq(FrameComposer.InputResult.Redundant, c.OnInput(0, Pkt(0, 1, (7, ButtonMask.Skill2)), 1), "duplicate redundant");
        c.OnInput(1, Pkt(0, 1, (2, 0)), 2);
        Compose(c, 2, frames);
        Eq("01-01-02-00", Hex(frames[0].Item2), "first input kept");
        Eq(1, c.DuplicateInputs[0], "duplicate counted");
    }

    private static void LateInputDropped()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (1, 0)), 0);
        Compose(c, 200, frames);
        Eq(FrameComposer.InputResult.Redundant, c.OnInput(1, Pkt(0, 1, (2, 0)), 201), "late input redundant");
        Eq(1, c.LateInputs[1], "late counted");
    }

    private static void RedundantWindow()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (1, 0), (1, 0), (1, 0)), 0);
        c.OnInput(1, Pkt(0, 1, (2, 0), (2, 0)), 0);
        Eq(2, Compose(c, 0, frames), "frames 1-2");
        // p2 重发 1..4 (1、2 已确认)
        Eq(FrameComposer.InputResult.Accepted, c.OnInput(1, Pkt(2, 1, (2, 0), (2, 0), (3, 0), (3, 0)), 10), "window accepted");
        Eq(1, Compose(c, 10, frames), "frame 3");
        Eq("01-00-03-00", Hex(frames[2].Item2), "frame 3 inputs");
        Eq(2, c.LateInputs[1], "two late in window");
    }

    private static void BeyondLeadIllegal()
    {
        var c = New(maxLead: 5);
        Eq(FrameComposer.InputResult.Accepted, c.OnInput(0, Pkt(0, 5, (0, 0)), 0), "frame 5 within lead");
        Eq(FrameComposer.InputResult.Illegal, c.OnInput(0, Pkt(0, 6, (0, 0)), 0), "frame 6 beyond lead");
        Eq(FrameComposer.InputResult.Illegal, c.OnInput(1, Pkt(0, 4, (0, 0), (0, 0), (0, 0)), 0), "packet crossing lead");
        Eq(1, c.IllegalPackets[1], "illegal counted");
        Eq(0u, c.InputAckOf(1), "illegal packet not applied");
    }

    private static void InvalidJoystickIllegal()
    {
        var c = New();
        Eq(FrameComposer.InputResult.Illegal, c.OnInput(0, Pkt(0, 1, (1, 0), (8, 0)), 0), "joystick 8");
        Eq(0u, c.InputAckOf(0), "nothing applied");
        Eq(FrameComposer.InputResult.Accepted, c.OnInput(0, Pkt(0, 1, (JoystickDir.None, 0), (7, 0)), 0), "255 and 7 ok");
    }

    private static void InputAckContiguousOrConfirmed()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.OnInput(0, Pkt(0, 1, (0, 0), (0, 0)), 0);
        c.OnInput(0, Pkt(0, 4, (0, 0)), 0);
        Eq(2u, c.InputAckOf(0), "contiguous 1-2 (4 has a gap)");
        c.OnInput(0, Pkt(0, 3, (0, 0)), 0);
        Eq(4u, c.InputAckOf(0), "gap filled");
        // p2 什么都没发，超时填充越过后 ack = 已确认帧
        Compose(c, 1000, frames);
        Eq(4u, c.Confirmed, "4 frames filled for p2");
        Eq(4u, c.InputAckOf(1), "ack follows confirmed");
    }

    private static void OfflinePlayerNotWaited()
    {
        var c = New();
        var frames = new List<(uint, byte[], int)>();
        c.Online[1] = false;
        c.OnInput(0, Pkt(0, 1, (1, 0)), 0);
        Eq(1, Compose(c, 0, frames), "confirmed without offline p2");
        Eq(0, c.Fills[1], "offline fill not counted");
        Eq(2, frames[0].Item3, "offline slot marked filled");
    }

    private static void NoOnlinePlayers()
    {
        var c = New();
        c.Online[0] = c.Online[1] = false;
        Eq(0, Compose(c, 10000, new List<(uint, byte[], int)>()), "nothing");
    }

    private static void StopsAtMaxFrames()
    {
        var c = New(maxFrames: 3);
        var frames = new List<(uint, byte[], int)>();
        for (uint f = 1; f <= 5 && f <= c.Confirmed + 30; f++)
        {
            c.OnInput(0, Pkt(0, f, (0, 0)), 0);
            c.OnInput(1, Pkt(0, f, (0, 0)), 0);
        }
        Eq(3, Compose(c, 0, frames), "3 frames");
        Eq(true, c.ReachedLimit, "limit");
        Eq(0, Compose(c, 10000, frames), "no more");
    }

    private static void RingWrapAround()
    {
        var c = New(maxLead: 30);
        var frames = new List<(uint, byte[], int)>();
        for (uint f = 1; f <= 1000; f++)
        {
            byte j = (byte)(f % 8);
            c.OnInput(0, Pkt(f - 1, f, (j, 0)), f);
            c.OnInput(1, Pkt(f - 1, f, ((byte)(7 - j), ButtonMask.Attack)), f);
            Compose(c, f, frames);
        }
        Eq(1000u, c.Confirmed, "1000 frames");
        bool allRight = frames.All(x => x.Item2[0] == x.Item1 % 8 && x.Item2[2] == 7 - x.Item1 % 8 && x.Item3 == 0);
        Eq(true, allRight, "all frames carry the right inputs");
    }

    // ---------------- 工具 ----------------

    private static FrameComposer New(int maxLead = 30, int timeout = 200, uint maxFrames = 18000) => new FrameComposer(2, maxLead, timeout, maxFrames);

    private static InputPacket Pkt(uint ack, uint first, params (byte joystick, ButtonMask buttons)[] inputs)
    {
        var p = new InputPacket { AckFrame = ack, FirstFrame = first, Count = inputs.Length };
        for (int i = 0; i < inputs.Length; i++)
        {
            p.Joysticks[i] = inputs[i].joystick;
            p.Buttons[i] = inputs[i].buttons;
        }
        return p;
    }

    private static int Compose(FrameComposer c, long now, List<(uint, byte[], int)> sink) =>
        c.Compose(now, (f, bytes, filled) => sink.Add((f, bytes.ToArray(), filled)));

    private static string Hex(byte[] b) => BitConverter.ToString(b).ToLowerInvariant();

    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: 期望 {expected}，实际 {actual}");
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception e)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {e.Message}");
        }
    }
}
