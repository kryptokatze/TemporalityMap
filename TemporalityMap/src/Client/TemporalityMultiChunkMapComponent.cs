using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

class TemporalityMultiChunkMapComponent : MultiChunkMapComponent
{
    public TemporalityMapLayer mapLayer;
    private int[][] pixelsToSet;
    private int sideLength = 96;
    private Vec3d chunkWorldPos;
    private Vec2f viewPos;
    private Vec3d mouseWorldPos;
    private const int chunkSize = 32;

    public TemporalityMultiChunkMapComponent(ICoreClientAPI capi, FastVec2i baseChunkCord, TemporalityMapLayer mapLayer) : base(capi, baseChunkCord)
    {
        this.mapLayer = mapLayer;
        chunkWorldPos = new Vec3d(baseChunkCord.X * chunkSize, 0.0, baseChunkCord.Y * chunkSize);
        viewPos = new Vec2f();
        mouseWorldPos = new Vec3d();
    }

    public override void Render(GuiElementMap map, float dt)
    {
        map.TranslateWorldPosToViewPos(chunkWorldPos, ref viewPos);
        capi.Render.Render2DTexture(Texture.TextureId, (int)(map.Bounds.renderX + (double)viewPos.X), (int)(map.Bounds.renderY + (double)viewPos.Y), (int)((float)Texture.Width * map.ZoomLevel), (int)((float)Texture.Height * map.ZoomLevel), renderZ, mapLayer.OverlayColor);
    }

    public override void Dispose()
    {
        base.Dispose();
        mapLayer = null;
        pixelsToSet = null;
    }
}