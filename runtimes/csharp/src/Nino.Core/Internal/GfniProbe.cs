namespace Nino.Core.Internal
{
    // A/B probe only (#301): GFNI off.
    internal static class GfniProbe
    {
        public static readonly bool On = System.Environment.GetEnvironmentVariable("NINO_PROBE_GFNI") == "1";
    }
}
