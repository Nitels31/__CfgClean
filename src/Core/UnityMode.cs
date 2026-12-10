// Per-run Unity profile: set by the interactive Y/N question or by --unity.
// It is intentionally not a persisted setting - the user is asked every run.
// (Moved here from the app layer so UnityDetector can live in Core.)
internal enum UnityMode
{
    Auto = 0,
    On = 1,
    Off = 2,
}
