using System;

namespace TSDynamicFoV.Presets
{
    internal sealed class ShadowPreset
    {
        public const int MaxNameLength = 28;
        public readonly string Name;
        public readonly int Darkness;
        public readonly int Desaturation;
        public readonly int CoolTint;

        public ShadowPreset(string name, int darkness, int desaturation, int coolTint)
        {
            if (!IsValidName(name)) throw new ArgumentException("Invalid preset name.", nameof(name));
            if ((uint)darkness > 100 || (uint)desaturation > 100 || (uint)coolTint > 100)
                throw new ArgumentOutOfRangeException(nameof(darkness), "Preset values must be percentages.");
            Name = name;
            Darkness = darkness;
            Desaturation = desaturation;
            CoolTint = coolTint;
        }

        public static bool IsValidName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name != name.Trim())
                return false;
            for (int i = 0; i < name.Length; ++i)
            {
                if (char.IsControl(name[i])) return false;
                if (!char.IsSurrogate(name[i])) continue;
                if (!char.IsSurrogatePair(name, i)) return false;
                ++i;
            }
            return true;
        }
    }

    internal sealed class PresetLibrary
    {
        public const int Count = 3;
        private readonly ShadowPreset[] _slots;
        public int Selected { get; }
        public ShadowPreset Active => _slots[Selected];
        public ShadowPreset this[int index] => _slots[index];

        public PresetLibrary(int selected, ShadowPreset dungeon, ShadowPreset city, ShadowPreset exploration)
        {
            if ((uint)selected >= Count) throw new ArgumentOutOfRangeException(nameof(selected));
            _slots = new[] { dungeon, city, exploration };
            if (Array.IndexOf(_slots, null) >= 0) throw new ArgumentNullException(nameof(dungeon));
            Selected = selected;
        }

        public static PresetLibrary Defaults() => new PresetLibrary(2,
            new ShadowPreset("Dungeon", 85, 45, 20),
            new ShadowPreset("City", 45, 15, 5),
            new ShadowPreset("Exploration", 60, 25, 12));

        public PresetLibrary Select(int index) => new PresetLibrary(index, _slots[0], _slots[1], _slots[2]);

        public PresetLibrary EditActive(ShadowPreset preset) => new PresetLibrary(Selected,
            Selected == 0 ? preset : _slots[0], Selected == 1 ? preset : _slots[1], Selected == 2 ? preset : _slots[2]);
    }
}
