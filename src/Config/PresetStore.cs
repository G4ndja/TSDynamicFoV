using BepInEx.Configuration;
using TSDynamicFoV.Presets;

namespace TSDynamicFoV.Config
{
    internal sealed class PresetStore
    {
        private readonly ConfigFile _config;
        private readonly ConfigEntry<int> _selection;
        private readonly Slot[] _slots = new Slot[PresetLibrary.Count];

        private sealed class Slot
        {
            public ConfigEntry<string> Name;
            public ConfigEntry<int> Darkness, Desaturation, CoolTint;
        }

        public PresetStore(ConfigFile config)
        {
            _config = config;
            var defaults = PresetLibrary.Defaults();
            _selection = config.Bind("Пресеты", "Selected", defaults.Selected,
                new ConfigDescription("Active shadow preset slot index.", new AcceptableValueRange<int>(0, PresetLibrary.Count - 1)));
            var percent = new ConfigDescription("Percentage (0-100).", new AcceptableValueRange<int>(0, 100));
            for (int i = 0; i < _slots.Length; i++)
            {
                string section = "Пресет " + (i + 1);
                var preset = defaults[i];
                _slots[i] = new Slot {
                    Name = config.Bind(section, "Name", preset.Name, "Preset display name."),
                    Darkness = config.Bind(section, "Darkness", preset.Darkness, percent),
                    Desaturation = config.Bind(section, "Desaturation", preset.Desaturation, percent),
                    CoolTint = config.Bind(section, "CoolTint", preset.CoolTint, percent)
                };
            }
        }

        public PresetLibrary Load()
        {
            var defaults = PresetLibrary.Defaults();
            ShadowPreset Read(int i)
            {
                var slot = _slots[i];
                string name = slot.Name.Value?.Trim();
                return new ShadowPreset(ShadowPreset.IsValidName(name) ? name : defaults[i].Name,
                    slot.Darkness.Value, slot.Desaturation.Value, slot.CoolTint.Value);
            }
            return new PresetLibrary(_selection.Value, Read(0), Read(1), Read(2));
        }

        public void Apply(PresetLibrary library)
        {
            bool auto = _config.SaveOnConfigSet;
            _config.SaveOnConfigSet = false;
            try
            {
                _selection.Value = library.Selected;
                for (int i = 0; i < _slots.Length; ++i)
                {
                    var slot = _slots[i];
                    var preset = library[i];
                    slot.Name.Value = preset.Name;
                    slot.Darkness.Value = preset.Darkness;
                    slot.Desaturation.Value = preset.Desaturation;
                    slot.CoolTint.Value = preset.CoolTint;
                }
            }
            finally { _config.SaveOnConfigSet = auto; }
        }

        public void Save(PresetLibrary library)
        {
            Apply(library);
            _config.Save();
        }
    }
}
