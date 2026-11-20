namespace DiscColorStudio;

internal static class SpatialLadder
{
    internal static void Prepare(Design d)
    {
        if(!d.UsesSpatialLadder)return;
        d.LadderModelVersion="spatial-ladder-response-1";d.Format="disc-color-design-v9";
    }
}
