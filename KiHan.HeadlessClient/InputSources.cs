using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Logic.Data;
using KiHan.Network.Battle;

namespace KiHan.HeadlessClient;

/// <summary>
/// 本机输入来源：在 LockstepCore 采样第 frameId 帧输入时调用 (与 Unity 采样键盘 / 人机输入的时机相同)
/// </summary>
public interface IInputSource
{
    string Name { get; }

    /// <summary>开局 (2003，会话已按 2011 阵容构建)</summary>
    void OnMatchStart(BattleSession session, int myGameId);

    /// <summary>换人之后 (与 Unity 人机相同，重置人机记忆)</summary>
    void OnSwapped();

    /// <summary>写入第 frameId 帧的输入 (传入时已清为无输入)</summary>
    void Fill(uint frameId, InputFrame input);
}

/// <summary>idle：什么都不按</summary>
public sealed class IdleInput : IInputSource
{
    public string Name => "idle";
    public void OnMatchStart(BattleSession session, int myGameId) { }
    public void OnSwapped() { }
    public void Fill(uint frameId, InputFrame input) { }
}

/// <summary>bot：MeleeBotBrain 控制本方当前出战角色，目标为对方出战角色 (与 Unity 人机同一份代码)</summary>
public sealed class BotInput : IInputSource
{
    private readonly IBotBrain _brain = MeleeBotBrain.Create();
    private BattleSession _session;
    private int _me;

    public string Name => "bot";

    public void OnMatchStart(BattleSession session, int myGameId)
    {
        _session = session;
        _me = myGameId;
        _brain.Reset();
    }

    public void OnSwapped() => _brain.Reset();

    public void Fill(uint frameId, InputFrame input)
    {
        if (_session == null) return;
        CharacterObj self = _session.FighterOf(_me);
        CharacterObj target = _session.FighterOf(_me == BattleSession.P1Slot ? BattleSession.P2Slot : BattleSession.P1Slot);
        if (self == null || target == null) return;
        _brain.Think(self, target, frameId, input);
    }
}

/// <summary>
/// random --seed N：输入只由 (种子, 客户端序号, 帧号) 决定，与网络时序无关，可复现。
/// 摇杆每 4~11 帧换一个方向 (含不动)，按键以较低概率按下
/// </summary>
public sealed class RandomInput : IInputSource
{
    private readonly ulong _seed;

    public RandomInput(long seed, int clientIndex)
    {
        _seed = Mix((ulong)seed * 0x9E3779B97F4A7C15UL + (ulong)clientIndex);
    }

    public string Name => "random";
    public void OnMatchStart(BattleSession session, int myGameId) { }
    public void OnSwapped() { }

    public void Fill(uint frameId, InputFrame input)
    {
        // 摇杆：按段保持方向，段长 4~11 帧 (段边界由种子决定)
        uint segment = frameId / 8;
        ulong h = Mix(_seed ^ (segment * 0xD6E8FEB86659FD93UL));
        int dir = (int)(h % 10);
        input.JoyStickDir = dir < 8 ? (byte)dir : JoystickDir.None;

        ulong b = Mix(_seed ^ (frameId * 0xA0761D6478BD642FUL) ^ 0x5bd1e995);
        ButtonMask buttons = ButtonMask.None;
        if (b % 100 < 18) buttons |= ButtonMask.Attack;
        if ((b >> 8) % 100 < 3) buttons |= ButtonMask.Skill1;
        if ((b >> 16) % 100 < 3) buttons |= ButtonMask.Skill2;
        if ((b >> 24) % 1000 < 8) buttons |= ButtonMask.Ultimate;
        if ((b >> 32) % 1000 < 5) buttons |= ButtonMask.Substitution;
        if ((b >> 40) % 1000 < 5) buttons |= ButtonMask.Secret;
        input.Buttons = buttons;
    }

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>replay &lt;file&gt;：按回放中本方 game_id 的输入上报 (超出回放帧数后不按)</summary>
public sealed class ReplayInput : IInputSource
{
    private readonly BattleReplay _replay;
    private int _me;

    public ReplayInput(BattleReplay replay) => _replay = replay;

    public string Name => "replay";

    public void OnMatchStart(BattleSession session, int myGameId) => _me = myGameId;
    public void OnSwapped() { }

    public void Fill(uint frameId, InputFrame input)
    {
        if (_me < 1 || _me > _replay.PlayerCount || frameId > _replay.FrameCount) return;
        int at = ((int)(frameId - 1) * _replay.PlayerCount + (_me - 1)) * 2;
        byte joystick = _replay.Frames[at];
        input.JoyStickDir = InputPacket.IsValidJoystick(joystick) ? joystick : JoystickDir.None;
        input.Buttons = (ButtonMask)_replay.Frames[at + 1];
    }
}
