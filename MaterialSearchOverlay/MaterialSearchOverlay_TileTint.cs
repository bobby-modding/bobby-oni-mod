using PeterHan.PLib.Core;
using Rendering;
using System.Collections.Generic;

using UnityEngine;

namespace BobbyModding.MaterialSearchOverlay {
    /// <summary>
    /// Per cell tint of the tile meshes the current search matched.
    /// <para>
    /// Block tiles are not <see cref="KBatchedAnimController"/>s: the game draws them as one
    /// generated mesh per 16 by 16 chunk, on <c>Grid.SceneLayer.TileMain</c>, which sits in
    /// front of the overlay's cell plane. <see cref="OverlayModes.Mode.UpdateHighlight"/> has
    /// nothing to tint on them and the plane is hidden behind them, so a searched tile or the
    /// element sealed inside one used to stay plain. The one thing the game offers is the
    /// vertex colour of that mesh, which <see cref="BlockTileRenderer.GetCellColour"/> supplies
    /// per cell and which is otherwise plain white. This class holds the colour that method
    /// should hand back, and the patches blend it in.
    /// </para>
    /// <para>
    /// Every block tile of the active world gets an entry, not only the matching ones: an
    /// unmatched tile takes <see cref="UNMATCHED_COLOR"/> so it joins the flat grey the cell
    /// plane paints over the rest of the map, which is what makes a matched tile stand out.
    /// A tile building the search lit up (its construction material matched, or its own name
    /// did) takes that target's colour brightened, and a tile whose own cell element matched
    /// takes the element colour, which is what makes water or oxygen sealed inside a Mesh Tile
    /// or a Gas Permeable Membrane show up: those tiles deliberately keep the element of the
    /// cell alive, and only the mesh hides it.
    /// </para>
    /// <para>
    /// Main thread only, and read only from the main thread: <see cref="Refresh"/> runs from
    /// the overlay's own main thread entry points and the game asks for a cell colour from
    /// <c>BlockTileRenderer</c>'s LateUpdate, never from the worker thread that paints the cell
    /// plane.
    /// </para>
    /// </summary>
    internal static class TileTint {
        /// <summary>
        /// How bright the brightest channel of a matched tile is drawn. The atlas texture is
        /// multiplied by the vertex colour, so this is a straight brightness lift rather than a
        /// blend, and it sits in the same range the game's own hover and selection highlights
        /// use (1.25 and 1.5). Tuning knob: raise it if matched tiles are hard to spot.
        /// </summary>
        internal const float MATCH_BRIGHTNESS = 1.5f;

        /// <summary>
        /// The multiplier an unmatched block tile is drawn with, so tiles join the grey backdrop
        /// the cell plane paints over everything else instead of keeping their own colours. The
        /// mesh texture is multiplied by this, so it lands a little darker than
        /// <see cref="MaterialSearchOverlay.NON_MATCHING_COLOR"/> on a bright atlas. Tuning
        /// knob: raise it if the tiles look too dark, lower it if matched ones do not stand out.
        /// </summary>
        internal static readonly Color UNMATCHED_COLOR = new Color(0.55f, 0.55f, 0.55f, 1f);

        /// <summary>The edge of one generated tile mesh chunk, in cells.</summary>
        private const int CHUNK_EDGE = 16;

        /// <summary>
        /// One tinted cell. The layer is the tile's own <see cref="BuildingDef.TileLayer"/>,
        /// kept because the mesh can only be rebuilt through that layer and the building is
        /// gone by the time a stale entry has to be dropped. The stamp is the refresh pass that
        /// last saw the cell, so entries whose tile disappeared are cleared without a second
        /// dictionary.
        /// </summary>
        private struct Entry {
            internal Color Color;

            internal ObjectLayer Layer;

            internal int Stamp;

            internal bool Matched;
        }

        /// <summary>
        /// Cells whose tint differs from what the mesh currently holds. Collected during a
        /// refresh and invalidated once at the end, so the mesh is rebuilt at most once per
        /// changed chunk instead of once per bookkeeping step.
        /// </summary>
        private struct DirtyCell {
            internal int Cell;

            internal ObjectLayer Layer;
        }

        private static readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();

        private static readonly List<DirtyCell> dirty = new List<DirtyCell>();

        private static readonly List<int> stale = new List<int>();

        /// <summary>
        /// Chunks already marked dirty by the current flush, keyed by layer and chunk index, so
        /// one rebuild call per chunk stands in for the thousands of cells it covers. Without
        /// this a refresh that re-colours the whole map would walk the render infos once per
        /// tile cell.
        /// </summary>
        private static readonly HashSet<long> rebuiltChunks = new HashSet<long>();

        private static int stamp;

        /// <summary>
        /// ONI's overlay pass renders the world through its own greyed out buffer, so a vertex
        /// colour on the tile mesh is thrown away before the compositor draws the frame. The
        /// matched cells are therefore also painted as one flat mesh on the <c>Overlay</c>
        /// layer, which the overlay camera draws on top of the world in its real colours.
        /// </summary>
        private static GameObject highlightObject;

        private static Mesh highlightMesh;

        private static MeshRenderer highlightRenderer;

        /// <summary>The world the highlight mesh belongs to, so a reload cannot leave a mesh
        /// from the old world cached while its GameObject has already been destroyed.</summary>
        private static Game highlightOwner;

        private static readonly List<Vector3> highlightVertices = new List<Vector3>();

        private static readonly List<Vector2> highlightUVs = new List<Vector2>();

        private static readonly List<Color> highlightColors = new List<Color>();

        private static readonly List<int> highlightTriangles = new List<int>();

        /// <summary>
        /// The colour the tile mesh at <paramref name="cell"/> should be drawn in. False when
        /// the cell holds no block tile at all, which leaves the mesh its normal white.
        /// </summary>
        internal static bool TryGet(int cell, out Color color) {
            if (entries.TryGetValue(cell, out var entry)) {
                color = entry.Color;
                return true;
            }
            color = Color.white;
            return false;
        }

        /// <summary>
        /// Drops every tint and rebuilds the meshes that carried one, so closing the overlay
        /// hands the tiles back exactly as the game drew them.
        /// </summary>
        internal static void Clear() {
            if (entries.Count == 0)
                return;
            dirty.Clear();
            foreach (var pair in entries)
                AddDirty(pair.Key, pair.Value.Layer);
            entries.Clear();
            stale.Clear();
            RebuildDirty();
            if (highlightObject != null)
                highlightObject.SetActive(false);
        }

        /// <summary>
        /// Drops the highlight mesh when its world is torn down. Without this a later refresh
        /// could try to show a GameObject that died with the old scene.
        /// </summary>
        internal static void DropHighlight() {
            if (highlightObject != null)
                Object.Destroy(highlightObject);
            if (highlightMesh != null)
                Object.Destroy(highlightMesh);
            highlightObject = null;
            highlightMesh = null;
            highlightRenderer = null;
            highlightOwner = null;
        }

        /// <summary>
        /// Rebuilds the snapshot from the current search and the current state of the map.
        /// Runs on the overlay's main thread entry points and on a short throttle while the
        /// overlay is open, because a tile can be built, deconstructed or have its element
        /// change without any of the other highlight machinery noticing.
        /// </summary>
        internal static void Refresh() {
            var overlay = MaterialSearchOverlay.Instance;
            var matches = overlay?.Matches;
            var colors = MaterialSearchOverlay.ElementColors;
            // A tint only means anything while this overlay is the one being drawn: the cell
            // colours, the row check boxes and the pause are all part of it. Anything else -
            // a search remembered from the last session, a world being torn down - gets the
            // tiles back instead of a colour nobody asked for.
            if (overlay == null || matches == null || matches.IsEmpty || colors == null ||
                    OverlayScreen.Instance == null ||
                    OverlayScreen.Instance.GetMode() != MaterialSearchOverlay.ID) {
                Clear();
                return;
            }
            stamp++;
            dirty.Clear();
            int tiles = 0, matched = 0;
            // Walked the way the game does it: every completed building that draws a block
            // tile mesh. Ordinary buildings have no BlockTileAtlas and are skipped.
            var buildings = Components.BuildingCompletes.Items;
            for (int i = 0; i < buildings.Count; i++) {
                var building = buildings[i];
                if (building == null)
                    continue;
                var def = building.Def;
                if (def == null || def.BlockTileAtlas == null)
                    continue;
                int cell = Grid.PosToCell(building);
                if (!Grid.IsValidCell(cell) || !Grid.IsActiveWorld(cell))
                    continue;
                tiles++;
                // Unchecking the row in the position list has to take the tile with it, the
                // same way it takes the entity highlight: a hidden tile is an unmatched tile,
                // so it greys out with the rest of the map.
                if (!LocationSelection.IsTargetHidden(building.gameObject) &&
                        TryMatch(overlay, matches, colors, building, cell, out var color)) {
                    matched++;
                    Store(cell, def.TileLayer, MatchColor(color), true);
                } else {
                    Store(cell, def.TileLayer, UNMATCHED_COLOR, false);
                }
            }
            DropStale();
            RebuildDirty(tiles, matched);
            BuildHighlight(matched);
        }

        /// <summary>
        /// The colour one block tile should be drawn in, or false when neither the building,
        /// the element inside it nor the natural backwall behind it matched. The building comes
        /// first: a Mesh Tile out of copper is a copper match even when the cell holds
        /// something else, and its own name match has to reach the mesh as well.
        /// </summary>
        private static bool TryMatch(MaterialSearchOverlay overlay, SearchMatches matches,
                Dictionary<SimHashes, Color> colors, BuildingComplete building, int cell,
                out Color color) {
            if (overlay.TryGetTargetColor(building.gameObject, out color))
                return true;
            // Same rule the cell plane uses, so a cell that is painted through the mesh's
            // holes and the mesh itself never disagree.
            var element = Grid.Element[cell];
            if (element != null && matches.Elements.Contains(element.id) &&
                    colors.TryGetValue(element.id, out color) &&
                    LocationSelection.IsTileVisible(cell))
                return true;
            // A Mesh Tile is transparent: the natural solid behind it stays in place and the
            // overlay paints that backwall through the holes. The opaque part of the same mesh
            // must take that colour too, otherwise a searched vein reads as a grey tile.
            if (BackwallManager.HasBackwall(cell)) {
                var backwallElement = BackwallManager.At(cell).Element;
                if (backwallElement != null && matches.Elements.Contains(backwallElement.id) &&
                        colors.TryGetValue(backwallElement.id, out color) &&
                        LocationSelection.IsBackwallVisible(cell))
                    return true;
            }
            color = Color.white;
            return false;
        }

        /// <summary>
        /// Turns a match swatch into the colour the mesh is actually drawn in. The swatch is
        /// first normalised so its brightest channel sits at 1, which keeps hue and saturation
        /// but throws away the flat swatch's own darkness: element colours are picked to be
        /// shown as flat cells, and multiplying one of those straight into the atlas texture
        /// made a matched tile darker than an untinted one instead of colouring it. After the
        /// normalisation the brightness lift puts that channel above white, so the tile reads as
        /// a bright coloured cell. The alpha is forced opaque so a translucent swatch cannot
        /// make its tile see through.
        /// </summary>
        private static Color MatchColor(Color swatch) {
            float max = Mathf.Max(swatch.r, Mathf.Max(swatch.g, swatch.b));
            // A swatch with no colour at all would multiply the tile away; keep it white
            // instead, so a near black element colour cannot turn into a hole in the map.
            if (max <= 0.05f)
                return new Color(MATCH_BRIGHTNESS, MATCH_BRIGHTNESS, MATCH_BRIGHTNESS, 1f);
            float scale = MATCH_BRIGHTNESS / max;
            return new Color(swatch.r * scale, swatch.g * scale, swatch.b * scale, 1f);
        }

        /// <summary>
        /// Records the tint for one cell and remembers it needs a rebuild, unless the mesh is
        /// already drawn in exactly that colour.
        /// </summary>
        private static void Store(int cell, ObjectLayer layer, Color color, bool matched) {
            if (entries.TryGetValue(cell, out var entry)) {
                if (entry.Color != color)
                    AddDirty(cell, layer);
                entry.Color = color;
                entry.Layer = layer;
                entry.Stamp = stamp;
                entry.Matched = matched;
                entries[cell] = entry;
                return;
            }
            entries[cell] = new Entry {
                Color = color, Layer = layer, Stamp = stamp, Matched = matched
            };
            AddDirty(cell, layer);
        }

        /// <summary>
        /// Builds the flat overlay mesh over every matched tile. The game's overlay pass draws
        /// world objects through a desaturated buffer, which discards the tile mesh's vertex
        /// colour; this mesh lives on the <c>Overlay</c> layer, drawn by the overlay camera on
        /// top of the composited world in its actual colours.
        /// </summary>
        private static void BuildHighlight(int matched) {
            if (matched <= 0) {
                if (highlightObject != null)
                    highlightObject.SetActive(false);
                return;
            }
            var owner = Game.Instance;
            if (highlightMesh == null || highlightObject == null ||
                    !ReferenceEquals(highlightOwner, owner))
                EnsureHighlightObject(owner);
            if (highlightMesh == null || highlightObject == null)
                return;
            highlightVertices.Clear();
            highlightUVs.Clear();
            highlightColors.Clear();
            highlightTriangles.Clear();
            foreach (var pair in entries) {
                if (!pair.Value.Matched)
                    continue;
                var center = Grid.CellToPosCCC(pair.Key, Grid.SceneLayer.Move);
                center.z = 1f;
                int first = highlightVertices.Count;
                highlightVertices.Add(center + new Vector3(-0.5f, -0.5f, 0f));
                highlightVertices.Add(center + new Vector3(0.5f, -0.5f, 0f));
                highlightVertices.Add(center + new Vector3(-0.5f, 0.5f, 0f));
                highlightVertices.Add(center + new Vector3(0.5f, 0.5f, 0f));
                highlightUVs.Add(new Vector2(0f, 0f));
                highlightUVs.Add(new Vector2(1f, 0f));
                highlightUVs.Add(new Vector2(0f, 1f));
                highlightUVs.Add(new Vector2(1f, 1f));
                // The mesh tint is meant for multiplying an atlas, so it is lifted above
                // white. On a flat quad it has to come back into range; keep the hue and a
                // little transparency so the tile underneath still reads through.
                var tint = pair.Value.Color;
                float peak = Mathf.Max(1f, Mathf.Max(tint.r, Mathf.Max(tint.g, tint.b)));
                tint = new Color(tint.r / peak, tint.g / peak, tint.b / peak, 0.33f);
                for (int i = 0; i < 4; i++)
                    highlightColors.Add(tint);
                highlightTriangles.Add(first);
                highlightTriangles.Add(first + 2);
                highlightTriangles.Add(first + 1);
                highlightTriangles.Add(first + 1);
                highlightTriangles.Add(first + 2);
                highlightTriangles.Add(first + 3);
            }
            highlightMesh.Clear();
            highlightMesh.SetVertices(highlightVertices);
            highlightMesh.SetUVs(0, highlightUVs);
            highlightMesh.SetColors(highlightColors);
            highlightMesh.SetTriangles(highlightTriangles, 0);
            highlightMesh.bounds = new Bounds(Vector3.zero,
                new Vector3(Grid.WidthInCells * 2f, Grid.HeightInCells * 2f, 10f));
            highlightObject.SetActive(highlightVertices.Count > 0);
        }

        /// <summary>Creates the single reusable highlight mesh and its white sprite material.</summary>
        private static void EnsureHighlightObject(Game owner) {
            // A stale mesh from a previous world is worthless: its GameObject died with the
            // scene, and calling SetActive on that cached reference throws every frame.
            DropHighlight();
            highlightOwner = owner;
            var shader = Shader.Find("Sprites/Default");
            if (shader == null)
                return;
            var texture = new Texture2D(1, 1, TextureFormat.ARGB32, false) {
                name = "MaterialSearchTileHighlight", filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            texture.SetPixel(0, 0, Color.white);
            texture.Apply();
            var material = new Material(shader) {
                name = "MaterialSearchTileHighlight", mainTexture = texture
            };
            highlightMesh = new Mesh { name = "MaterialSearchTileHighlight" };
            highlightObject = new GameObject("MaterialSearchTileHighlight");
            highlightObject.layer = LayerMask.NameToLayer("Overlay");
            if (owner != null)
                highlightObject.transform.SetParent(owner.transform, false);
            highlightObject.AddComponent<MeshFilter>().sharedMesh = highlightMesh;
            highlightRenderer = highlightObject.AddComponent<MeshRenderer>();
            highlightRenderer.sharedMaterial = material;
            highlightRenderer.shadowCastingMode =
                UnityEngine.Rendering.ShadowCastingMode.Off;
            highlightRenderer.receiveShadows = false;
            // Below the game's selection markers, but above the greyed out world.
            highlightRenderer.sortingOrder = -100;
            highlightObject.SetActive(false);
            Log.Debug("TileTint: overlay highlight mesh built on layer {0}".F(
                highlightObject.layer));
        }

        /// <summary>
        /// Queues one cell for a mesh rebuild. Cells outside the current grid are dropped: a
        /// world change resets the grid while the snapshot still holds the old indices, and a
        /// chunk index the renderer does not have would throw.
        /// </summary>
        private static void AddDirty(int cell, ObjectLayer layer) {
            if (Grid.IsValidCell(cell))
                dirty.Add(new DirtyCell { Cell = cell, Layer = layer });
        }

        /// <summary>
        /// Drops the cells no tile claimed this pass. Their layer comes from the entry that is
        /// going away, because the building that would have named it is already gone.
        /// </summary>
        private static void DropStale() {
            stale.Clear();
            foreach (var pair in entries) {
                if (pair.Value.Stamp != stamp)
                    stale.Add(pair.Key);
            }
            for (int i = 0; i < stale.Count; i++) {
                int cell = stale[i];
                AddDirty(cell, entries[cell].Layer);
                entries.Remove(cell);
            }
        }

        /// <summary>
        /// Marks the affected chunks dirty so the next render pass builds the mesh with the
        /// new colours. Same call the game makes when a tile's appearance changes, but once per
        /// chunk rather than once per cell: a search change re-colours every tile on the map.
        /// </summary>
        private static void RebuildDirty(int tiles = 0, int matched = 0) {
            int count = dirty.Count;
            if (count == 0)
                return;
            var world = World.Instance;
            var renderer = world == null ? null : world.blockTileRenderer;
            int width = Grid.WidthInCells;
            if (renderer != null && width > 0) {
                rebuiltChunks.Clear();
                for (int i = 0; i < count; i++) {
                    int cell = dirty[i].Cell;
                    var layer = dirty[i].Layer;
                    int chunkX = (cell % width) / CHUNK_EDGE;
                    int chunkY = (cell / width) / CHUNK_EDGE;
                    long key = ((long)(int)layer << 32) | ((long)chunkX << 16) | (long)chunkY;
                    if (!rebuiltChunks.Add(key))
                        continue;
                    renderer.Rebuild(layer, cell);
                }
            }
            dirty.Clear();
            Log.Debug("TileTint: {0} tiles ({1} matched), {2} chunks rebuilt".F(
                tiles, matched, count));
        }
    }
}
