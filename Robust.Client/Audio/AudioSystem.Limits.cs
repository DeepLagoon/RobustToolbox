using System.Collections.Generic;
using System.Runtime.InteropServices;
using Robust.Shared;
using Robust.Shared.GameObjects;

namespace Robust.Client.Audio;

public sealed partial class AudioSystem
{
    /*
     * Handles limiting concurrent sounds for audio to avoid blowing the source budget on one sound getting spammed.
     */

    private readonly Dictionary<string, int> _playingCount = new();
    private readonly Dictionary<EntityUid, string> _audioLimitOwners = new();

    private int _maxConcurrent;

    private void InitializeLimit()
    {
        Subs.CVar(CfgManager, CVars.AudioDefaultConcurrent, SetConcurrentLimit, true);
    }

    private void SetConcurrentLimit(int obj)
    {
        _maxConcurrent = obj;
    }

    private bool TryAudioLimit(EntityUid uid, string sound)
    {
        if (string.IsNullOrEmpty(sound))
            return true;

        if (_audioLimitOwners.ContainsKey(uid))
            return true;

        ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(_playingCount, sound, out _);

        if (count >= _maxConcurrent)
            return false;

        count++;
        _audioLimitOwners.Add(uid, sound);
        return true;
    }

    private void RemoveAudioLimit(EntityUid uid)
    {
        // Denied/failed loads also receive ComponentShutdown. Only release a slot this entity acquired.
        if (!_audioLimitOwners.Remove(uid, out var sound))
            return;

        if (!_playingCount.TryGetValue(sound, out var count))
            return;

        count--;

        if (count <= 0)
        {
            _playingCount.Remove(sound);
            return;
        }

        _playingCount[sound] = count;
    }
}
