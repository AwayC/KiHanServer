using System;
using System.Reflection.Emit;

namespace Naruto.Server.Logic;

[Flags]
public enum ButtonMask : byte
{
    None = 0,
    Attack = 1 << 0,
    Skill1 = 1 << 1,
    Skill2 = 1 << 2,
    Ultimate = 1 << 3,
    Substitution = 1 << 4, // 替身
    Secret = 1 << 5,       // 秘卷
    Summon = 1 << 6,        // 通灵
    other = 1 << 7,         // 预留
}

public class InputFrame // 6 bytes total
{
    public const int RawDataLength = 2; // 2 bytes of raw input data from client
    public const int DataLength = 6;
    
    public uint FrameId; // 4 bytes
    public byte JoyStickAngle; // 0-255

    public ButtonMask Buttons;
    
    // todo: 
    // public byte emojiId; // 0-255
}

public class RoomFrame
{
    public uint FrameId = 1; // 4 bytes
    public byte PlayerCount; // 1 byte, 0-255
    public Dictionary<byte, byte[]> InputFrames = []; // <gameId, InputFrame>, InputFrame 2 bytes, no frameId

    public int Serialize(byte[] buffer)
    {
        using var ms = new MemoryStream(buffer);
        using var writer = new BinaryWriter(ms);

        writer.Write((byte)ServerOpCode.GameFrameUpdate);

        writer.Write(FrameId);

        writer.Write((byte)InputFrames.Count);

        foreach (var kvp in InputFrames)
        {
            writer.Write(kvp.Key);   // GameId (1 byte)
            writer.Write(kvp.Value); // 2 bytes
        }

        // 总包长
        return (int)ms.Position;
    }
}