namespace Robust.Shared.Serialization;

/// <summary>
/// Internal count-only sink. A writer may advance over payload bytes whose exact
/// encoded size it already knows, without allocating or encoding those bytes.
/// Not implemented by real network payload streams.
/// </summary>
internal interface ISerializationByteCounter
{
    void CountUtf8String(string value);
}
