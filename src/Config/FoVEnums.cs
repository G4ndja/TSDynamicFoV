namespace TSDynamicFoV.Config
{
    public enum UiLanguage
    {
        En = 0,
        Ru = 1
    }

    public enum FoVRenderBackend
    {
        Custom = 0,
        Native = 1
    }

    public enum NativeShadowQuality
    {
        Soft = 0,
        Hard = 1
    }

    public enum VisionSourceMode
    {
        Auto = 0,
        SelectedOnly = 1,
        OwnedCreatures = 2,
        ActiveParty = 3
    }

    public enum DragUpdateMode
    {
        Smooth = 0,
        Reduced = 1,
        OnStop = 2,
        Immediate = 3,
        Smooth60Hz = 4
    }

    public enum PcfQuality
    {
        Fast1Tap = 0,
        Balanced5Tap = 1,
        Smooth9Tap = 2,
        Pcss = 3
    }

    public enum PcssRenderResolution
    {
        Full = 0,
        Half = 1
    }

    public enum CubemapResolutionOption
    {
        Res256 = 256,
        Res512 = 512,
        Res1024 = 1024
    }
}
