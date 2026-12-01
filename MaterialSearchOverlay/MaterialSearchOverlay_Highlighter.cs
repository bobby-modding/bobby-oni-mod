using PeterHan.PLib.Core;
using System.Collections.Generic;
using UnityEngine;

namespace BobbyModding.MaterialSearchOverlay {
    /// <summary>
    /// Where a highlighted entity came from. The position list uses this to explain a row
    /// ("Copper Ore (debris)") without having to work out again what the highlighter decided.
    /// </summary>
    internal enum HighlightSource {
        /// <summary>A creature, duplicant, plant, worn suit and anything else alive or built.</summary>
        Entity,
        /// <summary>A loose pickupable, i.e. debris, food, seeds, eggs, loose equipment.</summary>
        Debris,
        /// <summary>A completed building.</summary>
        Building,
        /// <summary>A building lit up because of what it holds, not for itself.</summary>
        Container
    }

    /// <summary>
    /// A search term resolved into concrete match sets. Built either from the raw search
    /// text or from a single dropdown selection, then handed to
    /// <see cref="SearchHighlighter"/> which turns it into cells and entity targets.
    /// </summary>
    internal sealed class SearchMatches {
        /// <summary>Elements matched by name; drives both the cell overlay and backwalls.</summary>
        internal readonly HashSet<SimHashes> Elements = new HashSet<SimHashes>();

        /// <summary>
        /// Prefab tags for equipment, food, plants, industrial products, artifacts and critter
        /// eggs, kept per kind rather than in one flat set. A generic sweep over loose items has
        /// to work out what an entity actually is before it can report a count for it, and a
        /// single flattened set would lose that.
        /// </summary>
        private readonly Dictionary<TargetKind, HashSet<Tag>> prefabs =
            new Dictionary<TargetKind, HashSet<Tag>>();

        /// <summary>True when at least one prefab backed kind matched.</summary>
        internal bool HasPrefabMatches => prefabs.Count > 0;

        /// <summary>
        /// The kind a prefab tag was matched as, or null if the tag was not matched. Ordered
        /// most specific first: a fertilizer is both a food and an industrial product, and
        /// reporting it as food is the more useful answer. Buildings are checked first: one
        /// matched by its own name should read as that building even when its prefab also
        /// carries a category tag of its own.
        /// </summary>
        internal TargetKind? PrefabKind(Tag prefabTag) {
            if (prefabTag == null || !prefabTag.IsValid)
                return null;
            if (HasPrefab(TargetKind.Building, prefabTag))
                return TargetKind.Building;
            if (HasPrefab(TargetKind.Equipment, prefabTag))
                return TargetKind.Equipment;
            if (HasPrefab(TargetKind.Artifact, prefabTag))
                return TargetKind.Artifact;
            if (HasPrefab(TargetKind.Plant, prefabTag))
                return TargetKind.Plant;
            if (HasPrefab(TargetKind.Seed, prefabTag))
                return TargetKind.Seed;
            if (HasPrefab(TargetKind.Food, prefabTag))
                return TargetKind.Food;
            if (HasPrefab(TargetKind.Egg, prefabTag))
                return TargetKind.Egg;
            if (HasPrefab(TargetKind.Industrial, prefabTag))
                return TargetKind.Industrial;
            return null;
        }

        /// <summary>True when <paramref name="prefabTag"/> was matched as this kind.</summary>
        internal bool HasPrefab(TargetKind kind, Tag prefabTag) {
            return prefabs.TryGetValue(kind, out var tags) && tags.Contains(prefabTag);
        }

        /// <summary>Creature species tags, matched against CreatureBrain.species.</summary>
        internal readonly HashSet<Tag> Species = new HashSet<Tag>();

        /// <summary>Bionic upgrade prefab tags; matched against installed and loose upgrades.</summary>
        internal readonly HashSet<Tag> Boosters = new HashSet<Tag>();

        /// <summary>True when the query resolved the bionic duplicant model.</summary>
        internal bool MatchBionics;

        /// <summary>True when the query resolved the non bionic duplicant model.</summary>
        internal bool MatchDupes;

        /// <summary>
        /// True when the query resolved the general artifact row rather than one named piece.
        /// Kept apart from <see cref="HasPrefab(TargetKind, Tag)"/> because the category row
        /// has no prefab tag of its own to match against.
        /// </summary>
        internal bool MatchAllArtifacts;

        /// <summary>True when the match set needs entity highlighting at all.</summary>
        internal bool HasEntityMatches => HasPrefabMatches || Species.Count > 0 ||
            Boosters.Count > 0 || MatchBionics || MatchDupes || MatchAllArtifacts;

        /// <summary>
        /// True when nothing matched at all, so the overlay can clear itself instead of
        /// leaving the previous highlight up.
        /// </summary>
        internal bool IsEmpty => Elements.Count == 0 && !HasEntityMatches;

        internal static SearchMatches FromQuery(string upperQuery) {
            var matches = new SearchMatches();
            if (string.IsNullOrEmpty(upperQuery))
                return matches;
            var entries = SearchIndex.Match(upperQuery);
            for (int i = 0; i < entries.Count; i++)
                matches.Include(entries[i]);
            return matches;
        }

        internal static SearchMatches FromSelection(SearchEntry entry) {
            var matches = new SearchMatches();
            if (entry != null)
                matches.Include(entry);
            return matches;
        }

        private void Include(SearchEntry entry) {
            if (entry == null)
                return;
            switch (entry.Kind) {
            case TargetKind.Material:
                Elements.Add(entry.Element);
                break;
            case TargetKind.Critter:
                Species.Add(entry.Tag);
                break;
            case TargetKind.Booster:
                Boosters.Add(entry.Tag);
                break;
            case TargetKind.Bionic:
                MatchBionics = true;
                break;
            case TargetKind.Duplicant:
                MatchDupes = true;
                break;
            case TargetKind.Artifact:
                // The general row is the only artifact entry that carries no prefab tag.
                if (entry.Tag == null)
                    MatchAllArtifacts = true;
                else
                    AddPrefab(TargetKind.Artifact, entry.Tag);
                break;
            default:
                AddPrefab(entry.Kind, entry.Tag);
                break;
            }
        }

        private void AddPrefab(TargetKind kind, Tag prefabTag) {
            if (!prefabs.TryGetValue(kind, out var tags)) {
                tags = new HashSet<Tag>();
                prefabs[kind] = tags;
            }
            tags.Add(prefabTag);
        }
    }

    /// <summary>
    /// Turns a <see cref="SearchMatches"/> into the set of entities that should glow, plus a
    /// per entity highlight colour.
    /// <para>
    /// This runs once per search or selection, not per frame: the returned objects are held
    /// onto and followed wherever they move afterwards, so anything spawned later shows up
    /// only after the search runs again.
    /// </para>
    /// <para>
    /// Every collector here is main thread only. The cell overlay reads its own snapshot
    /// array from the SimDebugView worker thread and must never reach anything below.
    /// </para>
    /// </summary>
    internal static class SearchHighlighter {
        /// <summary>
        /// Matched entities per kind, for the info label. Keyed by GameObject rather than by
        /// component instance: an entity is routinely reachable through several of its own
        /// components (a plant is a Uprootable, a Harvestable and a Pickupable; a piece of
        /// equipment is both an Equippable and a Pickupable), and a per component set counted
        /// a single object two or three times. <see cref="CountFor"/> turns these objects into
        /// item counts, expanding merged stacks.
        /// </summary>
        private static readonly Dictionary<TargetKind, HashSet<GameObject>> counted =
            new Dictionary<TargetKind, HashSet<GameObject>>();

        /// <summary>
        /// The kind each highlighted object was matched as, and where it came from. Keyed by
        /// GameObject for the same reason as <see cref="counted"/>: an entity is reachable
        /// through several components but must appear once in the position list. Only the first
        /// collector to claim an object writes here, matching the first-colour-wins rule in
        /// <see cref="Add(TargetKind, KMonoBehaviour, List{KMonoBehaviour},
        /// Dictionary{GameObject, Color}, bool, Color?, HighlightSource)"/>.
        /// </summary>
        private static readonly Dictionary<GameObject, TargetKind> targetKinds =
            new Dictionary<GameObject, TargetKind>();

        private static readonly Dictionary<GameObject, HighlightSource> targetSources =
            new Dictionary<GameObject, HighlightSource>();

        /// <summary>
        /// What kind of thing a highlighted object is and where it was found. False when the
        /// object is not in the current highlight set (already destroyed, or from a previous
        /// search).
        /// </summary>
        internal static bool TryGetTargetInfo(GameObject go, out TargetKind kind,
                out HighlightSource source) {
            kind = TargetKind.Material;
            source = HighlightSource.Entity;
            if (go == null)
                return false;
            bool known = targetKinds.TryGetValue(go, out kind);
            targetSources.TryGetValue(go, out source);
            return known;
        }

        /// <summary>
        /// How many items of a kind were matched; zero when the kind did not match. Countable
        /// items are counted in units rather than objects, because the game merges identical
        /// ones into a single stack: a storage holding 299 Arbor Acorns is one or a few pile
        /// objects whose <see cref="PrimaryElement.Units"/> is 299, and counting objects would
        /// report 59 seeds for it.
        /// </summary>
        internal static int CountFor(TargetKind kind) {
            if (!counted.TryGetValue(kind, out var set))
                return 0;
            int total = 0;
            foreach (var go in set) {
                if (go != null)
                    total += UnitsIn(go);
            }
            return total;
        }

        /// <summary>
        /// Number of matched objects of a kind, before stacks are expanded into units. Only
        /// useful for diagnostics: it is what <see cref="CountFor"/> would have reported if it
        /// counted entities instead of items.
        /// </summary>
        internal static int ObjectCountFor(TargetKind kind) {
            return counted.TryGetValue(kind, out var set) ? set.Count : 0;
        }

        /// <summary>
        /// How many items one matched object represents. Mirrors the rule the game itself uses
        /// in <c>Storage.Store</c> to choose between a count and a mass: a countable prefab
        /// reports its <see cref="PrimaryElement.Units"/>, everything else is a single entity.
        /// <para>
        /// Rounds rather than truncates because absorbing a pile adds masses, so a 299 unit
        /// stack can land on 298.9999 and truncation would silently lose a seed.
        /// </para>
        /// </summary>
        private static int UnitsIn(GameObject go) {
            var kPrefabID = go.GetComponent<KPrefabID>();
            var pe = go.GetComponent<PrimaryElement>();
            if (kPrefabID == null || pe == null ||
                    !Assets.IsTagCountable(kPrefabID.PrefabTag))
                return 1;
            return Mathf.Max(1, Mathf.RoundToInt(pe.Units));
        }

        /// <summary>
        /// Total mass and calories of the matched food. Reads the same deduplicated set as
        /// <see cref="CountFor"/>, so the figures describe exactly the food the search found.
        /// <para>
        /// Cooking ingredients such as Sleet Wheat Grain carry no <see cref="Edible"/> because
        /// their calorie value is zero, so their mass still has to be counted from the
        /// <see cref="PrimaryElement"/> alone. <paramref name="allHaveCalories"/> is false when
        /// any matched item has no calorie data, which tells the caller to show mass only.
        /// </para>
        /// </summary>
        internal static void FoodTotals(out float mass, out float calories,
                out bool allHaveCalories) {
            mass = 0f;
            calories = 0f;
            allHaveCalories = counted.TryGetValue(TargetKind.Food, out var set) &&
                set.Count > 0;
            if (!allHaveCalories)
                return;
            foreach (var go in set) {
                if (go == null)
                    continue;
                var pe = go.GetComponent<PrimaryElement>();
                if (pe != null)
                    mass += pe.Mass;
                var edible = go.GetComponent<Edible>();
                if (edible != null && edible.FoodInfo != null)
                    calories += edible.Calories;
                else
                    allHaveCalories = false;
            }
        }

        /// <summary>
        /// Clears the highlight colour of everything found last time and empties the target
        /// list, so a narrower search does not leave stale entities lit up.
        /// </summary>
        internal static void Reset(List<KMonoBehaviour> targets,
                Dictionary<GameObject, Color> colors) {
            for (int i = 0; i < targets.Count; i++) {
                var go = targets[i]?.gameObject;
                if (go == null)
                    continue;
                var anim = go.GetComponent<KBatchedAnimController>();
                if (anim != null) {
                    anim.HighlightColour = Color.clear;
                    anim.SetLayer(0);
                }
            }
            targets.Clear();
            colors.Clear();
            targetKinds.Clear();
            targetSources.Clear();
            foreach (var set in counted.Values)
                set.Clear();
        }

        /// <summary>
        /// Adds every entity matching <paramref name="matches"/> to the highlight sets. Safe to
        /// call repeatedly with the same matches to pick up entities that spawned since.
        /// </summary>
        internal static void Collect(SearchMatches matches, List<KMonoBehaviour> targets,
                Dictionary<GameObject, Color> colors) {
            if (matches == null)
                return;
            // Ordered most specific first. Add() keeps the first colour written for a given
            // entity, so the specific collectors get to claim their entities before the
            // generic prefab scans at the end.
            if (matches.Elements.Count > 0) {
                CollectElementEntities(matches, targets, colors);
                CollectStoredElements(matches, targets, colors);
            }
            if (matches.HasPrefabMatches) {
                CollectArtifacts(matches, targets, colors);
                CollectPlantsAndFood(matches, targets, colors);
                CollectEquipables(matches, targets, colors);
                CollectBuildings(matches, targets, colors);
                CollectStoredItems(matches, targets, colors);
            }
            if (matches.Species.Count > 0)
                CollectCreatures(matches, targets, colors);
            if (matches.MatchAllArtifacts)
                CollectAnyArtifacts(targets, colors);
            CollectDuplicants(matches, targets, colors);
            if (matches.HasPrefabMatches)
                CollectPickupables(matches, targets, colors);
        }

        /// <summary>
        /// True when the entity sits in the active world and in explored space. Fog of war is
        /// honoured so the overlay does not reveal hidden colony contents.
        /// </summary>
        internal static bool IsRevealed(KMonoBehaviour cmp) {
            if (cmp == null)
                return false;
            int cell = Grid.PosToCell(cmp);
            return Grid.IsValidCell(cell) && Grid.IsActiveWorld(cell) &&
                Grid.Visible[cell] > 20;
        }

        /// <summary>
        /// Drops the metadata kept for an entity that no longer exists. The highlight set and
        /// the counts already discard dead objects per frame; without this the kind and source
        /// lookups would hold them until the next search.
        /// </summary>
        internal static void ForgetTarget(GameObject go) {
            if (go == null)
                return;
            targetKinds.Remove(go);
            targetSources.Remove(go);
        }

        /// <summary>
        /// Registers an entity, keyed by its GameObject so that two collectors reaching the
        /// same object through different components still produce one entry and one count.
        /// <para>
        /// The colour is stored against the GameObject rather than the component that happened
        /// to match first, because the game asks for the colour of whichever component it is
        /// currently drawing. Keying on the component made a match silently fail to light up
        /// whenever the renderer offered a different one.
        /// </para>
        /// <para>
        /// <paramref name="count"/> is false for entities that are only there to be lit up,
        /// so that pointing at a container or a loose item cannot inflate the per kind tally.
        /// </para>
        /// </summary>
        private static void Add(TargetKind kind, KMonoBehaviour target,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors,
                bool count = true, Color? swatch = null,
                HighlightSource source = HighlightSource.Entity) {
            if (target == null)
                return;
            var go = target.gameObject;
            if (go == null)
                return;
            if (count) {
                if (!counted.TryGetValue(kind, out var set)) {
                    set = new HashSet<GameObject>();
                    counted[kind] = set;
                }
                set.Add(go);
            }
            if (!targetKinds.ContainsKey(go))
                targetKinds.Add(go, kind);
            if (!targetSources.ContainsKey(go))
                targetSources.Add(go, source);
            if (colors.ContainsKey(go))
                return;
            // A kind only has one colour, so anything matched as a bare "Material" would come
            // out in the same pale grey for every element. An explicit swatch lets a match
            // that knows which element it is colour itself.
            colors.Add(go, swatch ?? SearchIndex.SwatchFor(kind));
            targets.Add(target);
        }

        /// <summary>
        /// Adds a candidate if its prefab tag was matched as <paramref name="kind"/>.
        /// </summary>
        private static void TryAddPrefab(TargetKind kind, KMonoBehaviour candidate,
                SearchMatches matches, List<KMonoBehaviour> targets,
                Dictionary<GameObject, Color> colors,
                HighlightSource source = HighlightSource.Entity) {
            if (candidate == null || !IsRevealed(candidate))
                return;
            var kPrefabID = candidate.GetComponent<KPrefabID>();
            if (kPrefabID == null || !matches.HasPrefab(kind, kPrefabID.PrefabTag))
                return;
            Add(kind, candidate, targets, colors, source: source);
        }

        /// <summary>
        /// Adds a candidate of whatever kind its prefab tag was matched as, which is what a
        /// generic sweep needs since a loose item carries no useful component of its own.
        /// </summary>
        private static void TryAddMatchedPrefab(KMonoBehaviour candidate,
                SearchMatches matches, List<KMonoBehaviour> targets,
                Dictionary<GameObject, Color> colors,
                HighlightSource source = HighlightSource.Entity) {
            if (candidate == null || !IsRevealed(candidate))
                return;
            var kPrefabID = candidate.GetComponent<KPrefabID>();
            if (kPrefabID == null)
                return;
            var kind = matches.PrefabKind(kPrefabID.PrefabTag);
            if (kind == null)
                return;
            Add(kind.Value, candidate, targets, colors, source: source);
        }

        /// <summary>
        /// Entities whose primary element matched, covering exactly the two things the mass
        /// label already reports for an element search: the loose items counted as debris and
        /// the buildings counted as building mass.
        /// <para>
        /// Both are matched by element rather than by prefab, because that is how the mass
        /// walks identify them, and the two had to agree: a built ore smelter and a lump of
        /// ore have no prefab entry of their own, so when the search resolved to the element
        /// alone the label would report their mass with nothing on screen lighting up.
        /// </para>
        /// <para>
        /// Highlighted only. The element count is a count of cells, and folding entities into
        /// it would report a different number again.
        /// </para>
        /// </summary>
        private static void CollectElementEntities(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var pickupables = Components.Pickupables.Items;
            for (int i = 0; i < pickupables.Count; i++) {
                var pe = pickupables[i].GetComponent<PrimaryElement>();
                if (pe == null || !matches.Elements.Contains(pe.ElementID))
                    continue;
                Add(TargetKind.Material, pickupables[i], targets, colors, count: false,
                    swatch: MaterialSearchOverlay.ElementSwatchFor(pe.ElementID),
                    source: HighlightSource.Debris);
            }
            var buildings = Components.BuildingCompletes.Items;
            for (int i = 0; i < buildings.Count; i++) {
                var pe = buildings[i].GetComponent<PrimaryElement>();
                if (pe == null || !matches.Elements.Contains(pe.ElementID))
                    continue;
                Add(TargetKind.Material, buildings[i], targets, colors, count: false,
                    swatch: MaterialSearchOverlay.ElementSwatchFor(pe.ElementID),
                    source: HighlightSource.Building);
            }
        }

        /// <summary>
        /// Buildings that hold an element the search named, e.g. a Liquid Reservoir full of
        /// water or a Lavatory holding polluted water. A stored liquid is despawned inside its
        /// storage: the chunk sits in the building's <c>IStorage</c> and in neither the pickupable
        /// nor the building list, so <see cref="CollectElementEntities"/> never saw it and the
        /// legend reported the reservoir's mass with nothing on screen lighting up to show where
        /// that water was.
        /// <para>
        /// Highlighted only, and coloured with the element rather than with the building kind:
        /// the row is about the contents, so it wears the element's colour, and the count an
        /// element search reports stays a count of cells rather than growing by one per
        /// container.
        /// </para>
        /// <para>
        /// A building that is itself made of the element keeps its own row: this runs after
        /// <see cref="CollectElementEntities"/>, and <see cref="Add"/> lets the first writer
        /// keep a GameObject's kind, source and colour.
        /// </para>
        /// <para>
        /// Empty containers are skipped. An emptied reservoir still holds a zero mass chunk of
        /// its element, and lighting that up would draw a Contents row for water that is not
        /// there, with a mass of nothing to go with it.
        /// </para>
        /// </summary>
        private static void CollectStoredElements(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var buildings = Components.BuildingCompletes.Items;
            var lit = 0;
            for (int i = 0; i < buildings.Count; i++) {
                var building = buildings[i];
                if (building == null || !IsRevealed(building))
                    continue;
                if (!(building.GetComponent<IStorage>() is IStorage storage))
                    continue;
                var items = storage.GetItems();
                if (items == null)
                    continue;
                for (int j = 0; j < items.Count; j++) {
                    var item = items[j];
                    if (item == null)
                        continue;
                    var pe = item.GetComponent<PrimaryElement>();
                    if (pe == null || pe.Mass <= 0f || !matches.Elements.Contains(pe.ElementID))
                        continue;
                    Add(TargetKind.Material, building, targets, colors, count: false,
                        swatch: MaterialSearchOverlay.ElementSwatchFor(pe.ElementID),
                        source: HighlightSource.Container);
                    lit++;
                    break;
                }
            }
            Log.Debug("StoredElements: {0} containers hold the {1} searched element(s)".F(lit,
                matches.Elements.Count));
        }

        /// <summary>
        /// True when the prefab is one the game itself calls an artifact. Used for the general
        /// artifact row, which has no tag of its own and so cannot be resolved through the
        /// indexed tags.
        /// </summary>
        private static bool IsArtifactPrefab(KPrefabID kPrefabID) {
            return kPrefabID != null &&
                (kPrefabID.HasTag(GameTags.Artifact) || kPrefabID.HasTag(GameTags.Keepsake));
        }

        private static void TryAddAnyArtifact(KMonoBehaviour candidate,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            if (candidate == null || !IsRevealed(candidate))
                return;
            if (!IsArtifactPrefab(candidate.GetComponent<KPrefabID>()))
                return;
            Add(TargetKind.Artifact, candidate, targets, colors);
        }

        /// <summary>
        /// Every artifact in the colony, for the general artifact row. Walks all three places
        /// an artifact can turn up rather than only the space artifact list, because a relic
        /// that has been brought home is no longer a space artifact: it can be lying in a
        /// corridor, displayed in a museum, or sitting in a crate.
        /// </summary>
        private static void CollectAnyArtifacts(List<KMonoBehaviour> targets,
                Dictionary<GameObject, Color> colors) {
            var artifacts = Components.SpaceArtifacts.Items;
            for (int i = 0; i < artifacts.Count; i++)
                TryAddAnyArtifact(artifacts[i], targets, colors);
            var pickupables = Components.Pickupables.Items;
            for (int i = 0; i < pickupables.Count; i++)
                TryAddAnyArtifact(pickupables[i], targets, colors);
            var buildings = Components.BuildingCompletes.Items;
            for (int i = 0; i < buildings.Count; i++)
                TryAddAnyArtifact(buildings[i], targets, colors);
            // Held artifacts are despawned while stored, so there is nothing to light up, but
            // the building holding them is the thing worth going to look at.
            for (int i = 0; i < buildings.Count; i++) {
                var building = buildings[i];
                if (building == null || !IsRevealed(building))
                    continue;
                if (!(building.GetComponent<IStorage>() is IStorage storage))
                    continue;
                var items = storage.GetItems();
                if (items == null)
                    continue;
                for (int j = 0; j < items.Count; j++) {
                    if (items[j] == null || !IsArtifactPrefab(items[j].GetComponent<KPrefabID>()))
                        continue;
                    Add(TargetKind.Artifact, building, targets, colors,
                        source: HighlightSource.Container);
                    break;
                }
            }
        }

        /// <summary>
        /// Points at whatever is holding a matched item. Stored items are despawned while they
        /// are held, so there is no rendered object to light up, and they are in neither the
        /// assignable nor the pickupable list. The container is the thing the player can
        /// actually go and look at, so the building gets the highlight instead. Highlighted
        /// only: a rack holding a suit is not a second suit.
        /// </summary>
        private static void CollectStoredItems(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var buildings = Components.BuildingCompletes.Items;
            for (int i = 0; i < buildings.Count; i++) {
                var building = buildings[i];
                if (building == null || !IsRevealed(building))
                    continue;
                if (!(building.GetComponent<IStorage>() is IStorage storage))
                    continue;
                var items = storage.GetItems();
                if (items == null)
                    continue;
                for (int j = 0; j < items.Count; j++) {
                    var go = items[j];
                    if (go == null)
                        continue;
                    var kPrefabID = go.GetComponent<KPrefabID>();
                    if (kPrefabID == null)
                        continue;
                    var kind = matches.PrefabKind(kPrefabID.PrefabTag);
                    if (kind == null && !matches.Boosters.Contains(kPrefabID.PrefabTag))
                        continue;
                    Add(kind ?? TargetKind.Booster, building, targets, colors, count: false,
                        source: HighlightSource.Container);
                    break;
                }
            }
        }

        /// <summary>
        /// Free floating items, which covers debris, food, seeds, critter eggs, industrial
        /// products and any equipment lying on the floor. Runs last so it only claims what
        /// nothing else did.
        /// </summary>
        private static void CollectPickupables(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var items = Components.Pickupables.Items;
            for (int i = 0; i < items.Count; i++)
                TryAddMatchedPrefab(items[i], matches, targets, colors,
                    HighlightSource.Debris);
        }

        private static void CollectBuildings(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var items = Components.BuildingCompletes.Items;
            for (int i = 0; i < items.Count; i++)
                TryAddMatchedPrefab(items[i], matches, targets, colors,
                    HighlightSource.Building);
        }

        /// <summary>
        /// Plants, seeds and foods live on components that overlap arbitrarily (a crop is also
        /// harvestable and uprootable, a harvestable can be edible), so every relevant list is
        /// walked and the target set collapses the duplicates.
        /// </summary>
        private static void CollectPlantsAndFood(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var uprootables = Components.Uprootables.Items;
            for (int i = 0; i < uprootables.Count; i++)
                TryAddPrefab(TargetKind.Plant, uprootables[i], matches, targets, colors);
            var harvestables = Components.Harvestables.Items;
            for (int i = 0; i < harvestables.Count; i++)
                TryAddPrefab(TargetKind.Plant, harvestables[i], matches, targets, colors);
            var crops = Components.Crops.Items;
            for (int i = 0; i < crops.Count; i++)
                TryAddPrefab(TargetKind.Plant, crops[i], matches, targets, colors);
            var mutants = Components.MutantPlants.Items;
            for (int i = 0; i < mutants.Count; i++)
                TryAddPrefab(TargetKind.Plant, mutants[i], matches, targets, colors);
            var seeds = Components.PlantableSeeds.Items;
            for (int i = 0; i < seeds.Count; i++)
                TryAddPrefab(TargetKind.Seed, seeds[i], matches, targets, colors);
            var edibles = Components.Edibles.Items;
            for (int i = 0; i < edibles.Count; i++)
                TryAddPrefab(TargetKind.Food, edibles[i], matches, targets, colors);
        }

        private static void CollectArtifacts(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var artifacts = Components.SpaceArtifacts.Items;
            for (int i = 0; i < artifacts.Count; i++)
                TryAddPrefab(TargetKind.Artifact, artifacts[i], matches, targets, colors);
        }

        /// <summary>
        /// Equipment needs two passes. A worn suit has its KBatchedAnimController disabled
        /// by the game, so it cannot be lit up; the wearer is highlighted instead.
        /// </summary>
        private static void CollectEquipables(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var identities = Components.LiveMinionIdentities.Items;
            for (int i = 0; i < identities.Count; i++) {
                var identity = identities[i];
                if (identity == null || !IsRevealed(identity))
                    continue;
                var equipment = identity.GetEquipment();
                var slots = equipment?.Slots;
                if (slots == null)
                    continue;
                for (int s = 0; s < slots.Count; s++) {
                    if (!(slots[s]?.assignable is Equippable equippable))
                        continue;
                    var kPrefabID = equippable.GetComponent<KPrefabID>();
                    if (kPrefabID == null ||
                            !matches.HasPrefab(TargetKind.Equipment, kPrefabID.PrefabTag))
                        continue;
                    Add(TargetKind.Equipment, identity, targets, colors);
                    break;
                }
            }
            var assignables = Components.AssignableItems.Items;
            for (int i = 0; i < assignables.Count; i++) {
                if (!(assignables[i] is Equippable equippable) || equippable.isEquipped)
                    continue;
                TryAddPrefab(TargetKind.Equipment, equippable, matches, targets, colors);
            }
        }

        /// <summary>
        /// Critters have no component list of their own in this build, but every one of them
        /// carries a CreatureBrain and every Brain registers itself. MinionBrain is a sibling
        /// of CreatureBrain rather than a subclass, so the type check is required.
        /// </summary>
        private static void CollectCreatures(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var brains = Components.Brains.Items;
            for (int i = 0; i < brains.Count; i++) {
                if (!(brains[i] is CreatureBrain brain))
                    continue;
                if (brain.species == null || !matches.Species.Contains(brain.species))
                    continue;
                if (!IsRevealed(brain))
                    continue;
                Add(TargetKind.Critter, brain, targets, colors);
            }
        }

        /// <summary>
        /// Duplicants by model, plus the bionic duplicants wearing a searched booster. The two
        /// model searches are exact complements, so a plain duplicant search never lights up a
        /// bionic one and vice versa. All three resolve from the same identity pass.
        /// </summary>
        private static void CollectDuplicants(SearchMatches matches,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            if (matches.Boosters.Count > 0) {
                // Gathered first: an installed booster is still a live object sitting in the
                // bionic's storage, so it would otherwise be counted once as its own
                // component and again as the duplicant wearing it.
                var installed = new HashSet<BionicUpgradeComponent>();
                CollectInstalledBoosters(installed);
                CollectLooseBoosters(matches, installed, targets, colors);
            }
            if (!matches.MatchBionics && !matches.MatchDupes &&
                    matches.Boosters.Count == 0)
                return;
            var identities = Components.LiveMinionIdentities.Items;
            for (int i = 0; i < identities.Count; i++) {
                var identity = identities[i];
                if (identity == null || !IsRevealed(identity))
                    continue;
                var isBionic = identity.model == GameTags.Minions.Models.Bionic;
                if (isBionic ? matches.MatchBionics : matches.MatchDupes)
                    Add(isBionic ? TargetKind.Bionic : TargetKind.Duplicant, identity, targets,
                        colors);
                if (matches.Boosters.Count > 0 && isBionic &&
                        WearsMatchingBooster(identity, matches.Boosters))
                    Add(TargetKind.Booster, identity, targets, colors);
            }
        }

        private static bool WearsMatchingBooster(MinionIdentity identity,
                HashSet<Tag> boosters) {
            var monitor = identity.gameObject.GetSMI<BionicUpgradesMonitor.Instance>();
            var slots = monitor?.upgradeComponentSlots;
            if (slots == null)
                return false;
            for (int i = 0; i < slots.Length; i++) {
                var slot = slots[i];
                if (slot == null || !slot.HasUpgradeInstalled)
                    continue;
                if (boosters.Contains(slot.InstalledUpgradeID))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Every booster that is currently installed in a bionic, as the component instances
        /// themselves so they can be told apart from a loose booster of the same kind.
        /// </summary>
        private static void CollectInstalledBoosters(
                HashSet<BionicUpgradeComponent> into) {
            var identities = Components.LiveMinionIdentities.Items;
            for (int i = 0; i < identities.Count; i++) {
                if (identities[i] == null)
                    continue;
                var monitor = identities[i].gameObject.GetSMI<BionicUpgradesMonitor.Instance>();
                var slots = monitor?.upgradeComponentSlots;
                if (slots == null)
                    continue;
                for (int s = 0; s < slots.Length; s++) {
                    var installed = slots[s]?.installedUpgradeComponent;
                    if (installed != null)
                        into.Add(installed);
                }
            }
        }

        /// <summary>
        /// Boosters that are assigned but not installed sit in the bionic storage as
        /// assignables, and those are still physical objects worth pointing at. Installed ones
        /// are skipped: the duplicant wearing them already represents them.
        /// </summary>
        private static void CollectLooseBoosters(SearchMatches matches,
                HashSet<BionicUpgradeComponent> installed,
                List<KMonoBehaviour> targets, Dictionary<GameObject, Color> colors) {
            var assignables = Components.AssignableItems.Items;
            for (int i = 0; i < assignables.Count; i++) {
                if (!(assignables[i] is BionicUpgradeComponent booster))
                    continue;
                if (installed.Contains(booster))
                    continue;
                if (!IsRevealed(booster))
                    continue;
                var kPrefabID = booster.GetComponent<KPrefabID>();
                if (kPrefabID == null || !matches.Boosters.Contains(kPrefabID.PrefabTag))
                    continue;
                Add(TargetKind.Booster, booster, targets, colors);
            }
        }
    }
}
