using Lidgren.Network;
using Robust.Shared.Serialization;

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgConCmd : NetMessage
    {
        internal const int MaxCommandLength = 16 * 1024;

        public override MsgGroups MsgGroup => MsgGroups.Core;

        public string Text { get; set; }
        internal bool OverLimit => Text.Length > MaxCommandLength;

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            Text = buffer.ReadString();
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            buffer.Write(Text);
        }
    }
}
