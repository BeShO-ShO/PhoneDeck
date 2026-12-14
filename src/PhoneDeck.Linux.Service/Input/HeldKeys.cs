using PhoneDeck.Core;

namespace PhoneDeck.Linux.Input;

/// <summary>
/// The keys the phone believes are held. Every transition gives a report. A release only counts for
/// a key the phone saw pressed, so keys held while switching never reach it half-way.
/// </summary>
public sealed class HeldKeys
{
    private readonly List<byte> _usages = []; // oldest first
    private KeyModifiers _modifiers;

    public bool Any => _modifiers != KeyModifiers.None || _usages.Count > 0;

    /// <summary>The report's contents after this key changed, or null when nothing did.</summary>
    public (KeyModifiers Modifiers, byte[] Usages)? Change(int evdevCode, bool pressed)
    {
        if (!EvdevKeyMap.TryGetUsage(evdevCode, out var usage)) return null;

        if (EvdevKeyMap.IsModifier(usage))
        {
            var bit = EvdevKeyMap.ModifierFor(usage);
            var next = pressed ? _modifiers | bit : _modifiers & ~bit;
            if (next == _modifiers) return null;
            _modifiers = next;
        }
        else if (pressed)
        {
            if (_usages.Contains(usage)) return null;
            _usages.Add(usage);
        }
        else if (!_usages.Remove(usage)) return null;

        // With more than six held, a real keyboard reports the six most recent.
        return (_modifiers, _usages.TakeLast(6).ToArray());
    }

    public void Clear()
    {
        _modifiers = KeyModifiers.None;
        _usages.Clear();
    }
}
