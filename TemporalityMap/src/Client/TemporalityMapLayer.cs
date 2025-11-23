using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace Vintagestory.GameContent;

public class TemporalityMapLayer : RGBMapLayer
{
    public override string Title => "temporality";
    public override string LayerGroupCode => "temporality";
    public override EnumMapAppSide DataSide => EnumMapAppSide.Client;
    public override EnumMinMagFilter MinFilter => EnumMinMagFilter.Linear;
    public override EnumMinMagFilter MagFilter => EnumMinMagFilter.Nearest;
    public override MapLegendItem[] LegendItems
    {
        get
        {
            throw new NotImplementedException();
        }
    }

    public Vec4f OverlayColor = new Vec4f(1, 1, 1, 1);

    private ICoreClientAPI capi;
    private MapDB mapdb;
    private IWorldChunk[] chunksTmp;
    private const int chunksize = GlobalConstants.ChunkSize;
    private float mtThread1secAccum;
    private float genAccum;
    private float diskSaveAccum;
    private object chunksToGenLock = new object();
    private UniqueQueue<FastVec2i> chunksToGen = new UniqueQueue<FastVec2i>();
    private HashSet<FastVec2i> curVisibleChunks = new HashSet<FastVec2i>();
    private ConcurrentQueue<ReadyMapPiece> readyMapPieces = new ConcurrentQueue<ReadyMapPiece>();
    private Dictionary<FastVec2i, MapPieceDB> toSaveList = new Dictionary<FastVec2i, MapPieceDB>();
    private ConcurrentDictionary<FastVec2i, TemporalityMultiChunkMapComponent> loadedMapData = new ConcurrentDictionary<FastVec2i, TemporalityMultiChunkMapComponent>();

    private readonly SystemTemporalStability stabilitySystem;


    public string getMapDbFilePath()
    {
        string text = Path.Combine(GamePaths.DataPath, "Maps");
        GamePaths.EnsurePathExists(text);
        return Path.Combine(text, api.World.SavegameIdentifier + "-temporality.db");
    }

    public TemporalityMapLayer(ICoreAPI api, IWorldMapManager mapSink)
        : base(api, mapSink)
    {
        stabilitySystem = api.ModLoader.GetModSystem<SystemTemporalStability>();

        OverlayColor.A = ConfigManager.ConfigInstance.overlayAlpha;

        api.Event.ChunkDirty += OnChunkDirty;

        // Client Side 
        this.Active = false;
        capi = api as ICoreClientAPI;
        if (api.Side == EnumAppSide.Client)
        {
            api.World.Logger.Notification("Loading world map cache db...");
            mapdb = new MapDB(api.World.Logger);
            string errorMessage = null;
            string mapDbFilePath = getMapDbFilePath();
            mapdb.OpenOrCreate(mapDbFilePath, ref errorMessage, requireWriteAccess: true, corruptionProtection: true, doIntegrityCheck: false);
            if (errorMessage != null)
            {
                throw new Exception($"Cannot open {mapDbFilePath}, possibly corrupted. Please fix manually or delete this file to continue playing");
            }

            api.ChatCommands.GetOrCreate("tempomap")
                .BeginSubCommand("purgedb").WithDescription("purge the map db")
                    .HandleWith(delegate
                    {
                        mapdb.Purge();
                        return TextCommandResult.Success("Ok, db purged");
                    })
                .EndSubCommand()
                .BeginSubCommand("redraw")
                    .WithDescription("Redraw the map")
                    .HandleWith(OnMapCmdRedraw)
                .EndSubCommand();
        }
    }

    private TextCommandResult OnMapCmdRedraw(TextCommandCallingArgs args)
    {
        foreach (TemporalityMultiChunkMapComponent value in loadedMapData.Values)
        {
            value.ActuallyDispose();
        }

        loadedMapData.Clear();
        lock (chunksToGenLock)
        {
            foreach (FastVec2i curVisibleChunk in curVisibleChunks)
            {
                chunksToGen.Enqueue(curVisibleChunk.Copy());
            }
        }

        return TextCommandResult.Success("Redrawing map...");
    }

    // Taken from ChunkMapLayer.cs by Anego Studios 
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L160
    private void OnChunkDirty(Vec3i chunkCoord, IWorldChunk chunk, EnumChunkDirtyReason reason)
    {
        lock (chunksToGenLock)
        {
            if (!mapSink.IsOpened) return;

            FastVec2i tmpMccoord = new FastVec2i(chunkCoord.X / TemporalityMultiChunkMapComponent.ChunkLen, chunkCoord.Z / TemporalityMultiChunkMapComponent.ChunkLen);
            FastVec2i tmpCoord = new FastVec2i(chunkCoord.X, chunkCoord.Z);

            if (!loadedMapData.ContainsKey(tmpMccoord) && !curVisibleChunks.Contains(tmpCoord)) return;

            chunksToGen.Enqueue(new FastVec2i(chunkCoord.X, chunkCoord.Z));
        }
    }

    // Adapted from ChunkMapLayer.cs by Anego Studios 
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L206
    public override void OnLoaded()
    {
        if (api.Side == EnumAppSide.Server) return;

        chunksTmp = new IWorldChunk[api.World.BlockAccessor.MapSizeY / chunksize];

        BlockPos blockPos = new BlockPos(3);
        IList<Block> blocks = api.World.Blocks;
    }

    public override void ComposeDialogExtras(GuiDialogWorldMap guiDialogWorldMap, GuiComposer compo)
    {
        string key = "worldmap-layer-" + LayerGroupCode;

        ElementBounds dlgBounds =
            ElementStdBounds.AutosizedMainDialog
            .WithFixedPosition(
                (compo.Bounds.renderX + compo.Bounds.OuterWidth) / RuntimeEnv.GUIScale + 10,
                (compo.Bounds.renderY + compo.Bounds.OuterHeight) / RuntimeEnv.GUIScale - 95
            )
            .WithAlignment(EnumDialogArea.None)
        ;

        ElementBounds row = ElementBounds.Fixed(0, 0, 160, 25);

        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;
        bgBounds.WithChild(row);


        guiDialogWorldMap.Composers[key] =
            capi.Gui
                .CreateCompo(key, dlgBounds)
                .AddShadedDialogBG(bgBounds, false)
                .AddDialogTitleBar(Lang.Get("maplayer-"+LayerGroupCode), () => { guiDialogWorldMap.Composers[key].Enabled = false; })
                .BeginChildElements(bgBounds)
                    .AddSlider((newValue) => { ConfigManager.ConfigInstance.overlayAlpha = newValue / 100.0f; OverlayColor.A = ConfigManager.ConfigInstance.overlayAlpha; return true; }, row = row.BelowCopy(0, 5).WithFixedSize(125, 25), "alpha-slider")
                    // .AddSlider((newValue) => {}, 
                    // row = row.BelowCopy(0, 5).WithFixedSize(125, 25), "y-slider")
                .EndChildElements()
                .Compose()
        ;

        guiDialogWorldMap.Composers[key].GetSlider("alpha-slider").SetValues((int)(ConfigManager.ConfigInstance.overlayAlpha * 100), 0, 100, 1);

        guiDialogWorldMap.Composers[key].Enabled = true;
    }

    public override void OnMapClosedClient()
    {
        lock (chunksToGenLock)
        {
            chunksToGen.Clear();
        }

        curVisibleChunks.Clear();

        ConfigManager.SaveModConfig(api);
    }

    public override void Dispose()
    {
        if (loadedMapData != null)
        {
            foreach (TemporalityMultiChunkMapComponent value in loadedMapData.Values)
            {
                value?.ActuallyDispose();
            }
        }

        TemporalityMultiChunkMapComponent.DisposeStatic();
        base.Dispose();
    }

    public override void OnShutDown()
    {
        TemporalityMultiChunkMapComponent.tmpTexture?.Dispose();
        mapdb?.Dispose();
    }

    // Taken from ChunkMapLayer.cs by Anego Studios 
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L284
    public override void OnOffThreadTick(float dt)
    {
        genAccum += dt;
        if (genAccum < 0.1) return;
        genAccum = 0;

        int quantityToGen = chunksToGen.Count;
        while (quantityToGen > 0)
        {
            if (mapSink.IsShuttingDown) break;

            quantityToGen--;
            FastVec2i cord;

            lock (chunksToGenLock)
            {
                if (chunksToGen.Count == 0) break;
                cord = chunksToGen.Dequeue();
            }

            if (!api.World.BlockAccessor.IsValidPos(cord.X * chunksize, 1, cord.Y * chunksize)) continue;

            IMapChunk mc = api.World.BlockAccessor.GetMapChunk(cord.X, cord.Y);
            if (mc == null)
            {
                try
                {
                    MapPieceDB piece = mapdb.GetMapPiece(cord);
                    if (piece?.Pixels != null)
                    {
                        loadFromChunkPixels(cord, piece.Pixels);
                    }
                }
                catch (ProtoBuf.ProtoException)
                {
                    api.Logger.Warning("Failed loading map db section {0}/{1}, a protobuf exception was thrown. Will ignore.", cord.X, cord.Y);
                }
                catch (OverflowException)
                {
                    api.Logger.Warning("Failed loading map db section {0}/{1}, a overflow exception was thrown. Will ignore.", cord.X, cord.Y);
                }

                continue;
            }

            int[] tintedPixels = GenerateChunkImage(cord, mc);
            if (tintedPixels == null)
            {
                lock (chunksToGenLock)
                {
                    chunksToGen.Enqueue(cord);
                }

                continue;
            }

            toSaveList[cord.Copy()] = new MapPieceDB() { Pixels = tintedPixels };

            loadFromChunkPixels(cord, tintedPixels);
        }

        if (toSaveList.Count > 100 || diskSaveAccum > 4f)
        {
            diskSaveAccum = 0;
            mapdb.SetMapPieces(toSaveList);
            toSaveList.Clear();
        }
    }

    // Taken from ChunkMapLayer.cs by Anego Studios 
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L354
    public override void OnTick(float dt)
    {
        if (!readyMapPieces.IsEmpty)
        {
            int q = Math.Min(readyMapPieces.Count, 200);
            List<TemporalityMultiChunkMapComponent> modified = new();
            while (q-- > 0)
            {
                if (readyMapPieces.TryDequeue(out var mappiece))
                {
                    FastVec2i mcord = new FastVec2i(mappiece.Cord.X / TemporalityMultiChunkMapComponent.ChunkLen, mappiece.Cord.Y / TemporalityMultiChunkMapComponent.ChunkLen);
                    FastVec2i baseCord = new FastVec2i(mcord.X * TemporalityMultiChunkMapComponent.ChunkLen, mcord.Y * TemporalityMultiChunkMapComponent.ChunkLen);

                    if (!loadedMapData.TryGetValue(mcord, out TemporalityMultiChunkMapComponent mccomp))
                    {
                        loadedMapData[mcord] = mccomp = new TemporalityMultiChunkMapComponent(api as ICoreClientAPI, baseCord, this);
                    }

                    mccomp.setChunk(mappiece.Cord.X - baseCord.X, mappiece.Cord.Y - baseCord.Y, mappiece.Pixels);
                    modified.Add(mccomp);
                }
            }

            foreach (var mccomp in modified) mccomp.FinishSetChunks();
        }

        mtThread1secAccum += dt;
        if (mtThread1secAccum > 1)
        {
            List<FastVec2i> toRemove = new List<FastVec2i>();

            foreach (var val in loadedMapData)
            {
                TemporalityMultiChunkMapComponent mcmp = val.Value;

                if (!mcmp.AnyChunkSet || !mcmp.IsVisible(curVisibleChunks))
                {
                    mcmp.TTL -= 1;

                    if (mcmp.TTL <= 0)
                    {
                        FastVec2i mccord = val.Key;
                        toRemove.Add(mccord);
                        mcmp.ActuallyDispose();
                    }
                }
                else
                {
                    mcmp.TTL = TemporalityMultiChunkMapComponent.MaxTTL;
                }
            }

            foreach (var val in toRemove)
            {
                loadedMapData.TryRemove(val, out _);
            }

            mtThread1secAccum = 0;
        }
    }

    public override void Render(GuiElementMap mapElem, float dt)
    {
        if (!base.Active)
        {
            return;
        }

        foreach (KeyValuePair<FastVec2i, TemporalityMultiChunkMapComponent> loadedMapDatum in loadedMapData)
        {
            loadedMapDatum.Value.Render(mapElem, dt);
        }
    }

    public override void OnMouseMoveClient(MouseEvent args, GuiElementMap mapElem, StringBuilder hoverText)
    {
        if (!base.Active)
        {
            return;
        }
    }

    public override void OnMouseUpClient(MouseEvent args, GuiElementMap mapElem)
    {
        if (!base.Active)
        {
            return;
        }

        foreach (KeyValuePair<FastVec2i, TemporalityMultiChunkMapComponent> loadedMapDatum in loadedMapData)
        {
            loadedMapDatum.Value.OnMouseUpOnElement(args, mapElem);
        }
    }

    private void loadFromChunkPixels(FastVec2i cord, int[] pixels)
    {
        readyMapPieces.Enqueue(new ReadyMapPiece
        {
            Pixels = pixels,
            Cord = cord
        });
    }

    // Taken from ChunkMapLayer.cs by Anego Studios 
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L452
    public override void OnViewChangedClient(List<FastVec2i> nowVisible, List<FastVec2i> nowHidden)
    {
        foreach (var val in nowVisible)
        {
            curVisibleChunks.Add(val);
        }

        foreach (var val in nowHidden)
        {
            curVisibleChunks.Remove(val);
        }

        lock (chunksToGenLock)
        {
            foreach (FastVec2i cord in nowVisible)
            {
                FastVec2i tmpMccoord = new FastVec2i(cord.X / TemporalityMultiChunkMapComponent.ChunkLen, cord.Y / TemporalityMultiChunkMapComponent.ChunkLen);

                int dx = cord.X % TemporalityMultiChunkMapComponent.ChunkLen;
                int dz = cord.Y % TemporalityMultiChunkMapComponent.ChunkLen;
                if (dx < 0 || dz < 0) continue;

                if (loadedMapData.TryGetValue(tmpMccoord, out TemporalityMultiChunkMapComponent mcomp))
                {
                    if (mcomp.IsChunkSet(dx, dz)) continue;
                }

                chunksToGen.Enqueue(cord.Copy());
            }
        }

        foreach (FastVec2i cord in nowHidden)
        {
            if (cord.X < 0 || cord.Y < 0) continue;

            FastVec2i mcord = new FastVec2i(cord.X / TemporalityMultiChunkMapComponent.ChunkLen, cord.Y / TemporalityMultiChunkMapComponent.ChunkLen);

            if (loadedMapData.TryGetValue(mcord, out TemporalityMultiChunkMapComponent mc))
            {
                mc.unsetChunk(cord.X % TemporalityMultiChunkMapComponent.ChunkLen, cord.Y % TemporalityMultiChunkMapComponent.ChunkLen);
            }
        }
    }

    // Adapted from ChunkMapLayer.cs by Anego Studios
    // https://github.com/anegostudios/vsessentialsmod/blob/e9dbc197df1a329b5b8789e2aa086b525ff4d3c8/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs#L507
    public int[] GenerateChunkImage(FastVec2i chunkPos, IMapChunk mc)
    {
        Vec2i localPos = new Vec2i();

        for (int chunkY = 0; chunkY < chunksTmp.Length; chunkY++)
        {
            chunksTmp[chunkY] = capi.World.BlockAccessor.GetChunk(chunkPos.X, chunkY, chunkPos.Y);
            if (chunksTmp[chunkY] == null || !(chunksTmp[chunkY] as IClientChunk).LoadedFromServer)
            {
                return null;
            }
        }

        int[] heatImage = new int[chunksize * chunksize];
        for (int k = 0; k < heatImage.Length; k++)
        {
            int y = mc.RainHeightMap[k];
            int topChunkIndex = y / chunksize;
            if (topChunkIndex >= chunksTmp.Length)
            {
                continue;
            }

            MapUtil.PosInt2d(k, chunksize, localPos);
            int lx = localPos.X;
            int lz = localPos.Y;

            heatImage[k] = getColor(chunksize * chunkPos.X + localPos.X, y, chunksize * chunkPos.Y + localPos.Y);
        }

        for (int n = 0; n < chunksTmp.Length; n++)
        {
            chunksTmp[n] = null;
        }

        return heatImage;
    }
    
    // Gen rgba code by stability value for certain point
    
    private int getColor(int x, int y, int z)
    {
        float rawStability = stabilitySystem.GetTemporalStability(x, y, z);
        
        // if (rawStability == 1.5f) return ColorUtil.ClearAlpha;
        
        float normVal = rawStability / 1.5f;

        return lerpGreenToRed(normVal);
    }

    private int lerpGreenToRed(float value)
    {
        return GameMath.LerpRgbaColor(value, ColorUtil.ColorFromRgba(215, 48, 39, 255), ColorUtil.ColorFromRgba(0, 104, 55, 255));
    }

    private int dummyLerpBluetoRed(float value)
    {
        return ColorUtil.ColorFromRgba((int)((1-value)*255), 0, (int)(value*255), 255);
    }
}