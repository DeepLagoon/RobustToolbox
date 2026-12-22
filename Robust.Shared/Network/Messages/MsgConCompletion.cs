using Lidgren.Network;
using Robust.Shared.Serialization;

namespace Robust.Shared.Network.Messages;

#nullable disable

public sealed class MsgConCompletion : NetMessage
{
    internal const int MaxArguments = 1024;
    // Both the raw line and the split arguments can be present as UTF-8 strings.
    private const int MaxPayloadBytes = 2 * MsgConCmd.MaxCommandLength * 3 + (MaxArguments + 1) * 5;

    internal bool OverLimit { get; private set; }

    public override MsgGroups MsgGroup => MsgGroups.Command;

    public int Seq { get; set; }
    public string[] Args { get; set; }

    public string ArgString { get; set; }

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
    {
        Seq = buffer.ReadInt32();

        var len = buffer.ReadVariableInt32();

        // Keep the sequence number for an empty response, without allocating an
        // array from an unchecked count or decoding an oversized request.
        OverLimit = (uint) len > MaxArguments || buffer.LengthBits - buffer.Position > MaxPayloadBytes * 8;
        if (OverLimit)
        {
            Args = [];
            ArgString = string.Empty;
            return;
        }

        buffer.AssertAtLeastSize(len * NetMessageExt.MinSizeOfString);

        Args = new string[len];
        var remaining = MsgConCmd.MaxCommandLength;
        for (var i = 0; i < len; i++)
        {
            Args[i] = buffer.ReadString();
            remaining -= Args[i].Length;
        }

        ArgString = buffer.ReadString();
        OverLimit = remaining < 0 || ArgString.Length > MsgConCmd.MaxCommandLength;
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
    {
        buffer.Write(Seq);

        buffer.WriteVariableInt32(Args.Length);
        foreach (var arg in Args)
        {
            buffer.Write(arg);
        }

        buffer.Write(ArgString);
    }
}
