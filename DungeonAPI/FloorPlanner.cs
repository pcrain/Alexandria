using Alexandria.ItemAPI; // CopyDefinitionFrom

namespace Alexandria.DungeonAPI;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Dungeonator;

using static TilesetIndexMetadata; // TilesetFlagType
using static SimpleTilesetAnimationSequence; // TilesetSequencePlayStyle
using static GlobalDungeonData; // ValidTilesets

/* TODO:
    for 1.0:
      - wire FloorPlanner into Alexandria as an optional floorPlanning callback to DungeonFactoryData
        - floorPlanning an Action<FloorPlanner> that passes in a FloorPlanner created, processed, and assembled the first time a floor loads, and cached for later loads
        - i.e., the function only runs the first time a floor loads. Create() is called before the function, and Assemble() is called after the function, so both can be internal
      - add MODDEDGEON custom tileset and appropriate handlers
      - add some kind of class and dictionary lookup for holding various extra bits of metadata for modded floors

    for 1.1:
      - custom shaders / materials on tiles would be nice eventually, but for now they're all stuck with Brave/LitTk2dCustomFalloffCutout
      - add support for channel grids (random, winding strips of path tiles more cohesive than floors but more dynamic than carpets)
      - some way to properly visualize missing tiles that doesn't require importing thousands of sprites (e.g., a proper placeholder tileset)
      - AOTileIndices and TilesetIndexMetaData should be documented better

    for 1.2+:
      - minecart rail behaviors for each floor
      - custom ambient occlusion tiles
      - custom enemy injections
      - custom floor damage types
      - custom BonusEnemySpawns settings
      - add support for ceiling tiles used by Rat floor
*/

/* NOTE: Useful notes so far:
  - AOTileIndices stands for, presumably, Ambient Occlusion tile indices, and controls an extra darkening gradient over tiles
  - TilesetFlagType is used for cover-all replacements of floor tiles when they wouldn't otherwise be determined by the DungeonMaterial,
      but they can only be applied to up to three "roomVisualTypeIndex"es via dungeonRoomSubType, secondRoomSubType, and thirdRoomSubType
  - floorSquares are what determine the presence of 2x2 and 3x3 tiles on the floor, while neighbor tiles only apply to face walls
  - animated neighbor tiles only work if all neighbor tk2dSpriteDefinitions share the same Material
  - the OFFICEGEON tileset is constantly overriding the floor's music, so that probably needs to be patched by individual mod authors
*/

/// <summary>
/// FloorPlanner is a helper class designed to assist with implementing a custom tileset for a floor.<br/>
/// FloorPlanner includes functionality for working with sprites in an existing sprite collection and adding them as tiles to one
///  or more DungeonMaterials (a.k.a., room visual subtypes) simultaneously. Once finished, the FloorPlan can be Assemble()'d and
///  assigned to a Dungeon via the SetFloorPlan() extension method.
/// </summary>
public partial class FloorPlanner // public API
{
  /// <summary>Additional, optional metadata for setting up weighted, animated, neighbored, or raw tiles.</summary>
  public class FPData
  {
    /// <summary>The weight of the tile among all of its variants</summary>
    public float weight = 1.0f;

    /// <summary>
    /// A list of tk2dSpriteDefinition names in the currently-active tk2dSpriteCollectionData from which to build an animated tile.<br/>
    /// These frames are *in addition to* the sprite name passed to AddXXX(), so animations will consist of sprite, animFrames[0], animFrames[1], etc.
    /// </summary>
    public List<string> animFrames = null;

    /// <summary>The animation rate for an animated tile, in frames per second.</summary>
    public float fps = 4.0f;

    /// <summary>
    /// The animation type for the tile.<br/>
    /// - SIMPLE_LOOP just loops the animation normally<br/>
    /// - DELAYED_LOOP loops the animation normally pauses between loopDelayMin and loopDelayMax seconds between loops<br/>
    /// - RANDOM_FRAMES randomly selects sprites from the list of animation frames at the targeted FPS.<br/>
    /// - TRIGGERED_ONCE is currently undocumented and unimplemented.<br/>
    /// - LOOPCEPTION is currently undocumented and unimplemented.<br/>
    /// </summary>
    public TilesetSequencePlayStyle loopType = TilesetSequencePlayStyle.SIMPLE_LOOP;

    /// <summary>For DELAYED_LOOP animations, determines the minimum amount of time to pause between loops.</summary>
    public float loopDelayMin = 1.0f;

    /// <summary>For DELAYED_LOOP animations, determines the maximum amount of time to pause between loops.</summary>
    public float loopDelayMax = 3.0f;

    /// <summary>For any animation type, determines whether the animation starts on a random animation frame.</summary>
    public bool randomStartFrame = false;

    /// <summary>An optional name for a required neighbor tile to the north of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborN = null;

    /// <summary>An optional name for a required neighbor tile to the northeast of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborNE = null;

    /// <summary>An optional name for a required neighbor tile to the east of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborE = null;

    /// <summary>An optional name for a required neighbor tile to the southeast of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborSE = null;

    /// <summary>An optional name for a required neighbor tile to the south of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborS = null;

    /// <summary>An optional name for a required neighbor tile to the southwest of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborSW = null;

    /// <summary>An optional name for a required neighbor tile to the west of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborW = null;

    /// <summary>An optional name for a required neighbor tile to the northwest of this one. Note that only face walls support neighbor tiles.</summary>
    public string neighborNW = null;

    /// <summary>
    /// An optional list of animation frames for the required neighbor tile north of this one.
    /// If non-null, must be the same length as animFrames.
    /// </summary>
    public List<string> neighborNAnimFrames = null;

    /// <summary>A callback for mapping an active DungeonMaterial to a specific TileIndexList, so tiles can be added to lists not directly supported by the current API.</summary>
    public Func<DungeonMaterial, TileIndexList> rawCallback = null;

    /// <summary>Returns true iff the current tile has any neighbor tiles defined.</summary>
    public bool AnyNeighbors()
    {
      return
        !string.IsNullOrEmpty(this.neighborN)  ||
        !string.IsNullOrEmpty(this.neighborNE) ||
        !string.IsNullOrEmpty(this.neighborE)  ||
        !string.IsNullOrEmpty(this.neighborSE) ||
        !string.IsNullOrEmpty(this.neighborS)  ||
        !string.IsNullOrEmpty(this.neighborSW) ||
        !string.IsNullOrEmpty(this.neighborW)  ||
        !string.IsNullOrEmpty(this.neighborNW);
    }
  }

  /// <summary>Create a new FloorPlanner for building a tileset out of.</summary>
  public static FloorPlanner Create(Dungeon dungeon, int debugLevel = 0)
  {
    // create a new FloorPlanner
    FloorPlanner fp = _ActiveFP = new();
    // set the initial debug level
    fp._debugLevel = debugLevel;
    // deep copy all of the DungeonMaterials from the reference dungeon
    fp._allMaterials = dungeon.roomMaterialDefinitions.Select(dm => dm.Clone()).ToArray();
    // duplicate the original tileset and add placeholder sprites
    fp._tileset = fp.CreateBasicTileset(dungeon.tileIndices);
    // duplicate the TileIndices
    fp._tileIndices = dungeon.tileIndices.Clone();
    // set the sprite collection for our new TileIndices to our placholder tileset
    fp._tileIndices.dungeonCollection = fp._tileset;
    // determine the number of sprite definitions currently in the placeholder tileset
    fp._nextDefIndex = fp._tileset.spriteDefinitions.Length;
    // determine and preprocess the unique materials for the Dungeon
    foreach (DungeonMaterial dm in fp._allMaterials)
      fp._activeMaterials.AddUnique(dm);
    // preprocess our TileIndices and DungeonMaterials to make things we understand work sanely
    fp.PreprocessFloorPlan();
    // apply some hacks to make things we don't understand work sanely
    fp.ApplyTemporaryHackyFixesForThingsWeDontUnderstand();
    // return the FloorPlanner for further processing
    return fp;
  }

  /// <summary>Mark a FloorPlanner as finalized and ready for use</summary>
  public FloorPlanner Assemble()
  {
    if (this._assembled)
    {
      DebugWarn($"tried to assemble a floor plan that was already assembled!");
      return null;
    }

    // add all of the new sprite definitions that we need
    int oldLength = this._tileset.spriteDefinitions.Length;
    int curLength = oldLength;
    DebugLog($"Assembling {this._pendingDefs.Count} new tile definitions", 1);
    Array.Resize(ref this._tileset.spriteDefinitions, curLength + this._pendingDefs.Count);
    List<Material> pendingMaterials = new();
    if (this._pendingDefs.Count > 0)
    {
      if (this._unifyMaterials)
      {
        DebugLog($"Unifying materials for pending sprite definitions", 2);
        Material defaultTilesetMaterial = this._pendingDefs[0].materialInst;
        if (!this._tileset.materials.Contains(defaultTilesetMaterial))
          pendingMaterials.AddUnique(defaultTilesetMaterial);
        foreach (tk2dSpriteDefinition newDef in this._pendingDefs)
        {
          this._tileset.spriteDefinitions[curLength++] = newDef;
          newDef.material = newDef.materialInst = defaultTilesetMaterial;
        }
      }
      else
      {
        DebugLog($"Gathering materials for pending sprite definitions", 2);
        foreach (tk2dSpriteDefinition newDef in this._pendingDefs)
        {
          this._tileset.spriteDefinitions[curLength++] = newDef;
          if (!this._tileset.materials.Contains(newDef.materialInst))
            pendingMaterials.AddUnique(newDef.materialInst);
        }
      }
    }

    // fix up material for sprite definitions, if necessary
    if (pendingMaterials.Count > 0)
    {
        DebugLog($"Assembling {pendingMaterials.Count} pending sprite definition materials", 1);
        int oldMatLength = this._tileset.materials.Length;
        int newMatLength = oldMatLength + pendingMaterials.Count;
        Array.Resize(ref this._tileset.materials, newMatLength);
        for (int i = oldMatLength; i < newMatLength; ++i)
          this._tileset.materials[i] = pendingMaterials[i - oldMatLength];
    }
    this._tileset.inst.materialInsts = this._tileset.materials;
    this._tileset.spriteNameLookupDict = null;
    this._tileset.InitDictionary();

    // remove the tile types from unused definitions so they don't intermix with the tiles we specifically added
    DebugLog("Removing tile types from unused sprite definitions", 2);
    for (int i = 0; i < oldLength; ++i)
      this._tileset.spriteDefinitions[i].metadata.type = 0;

    // reset materials
    DebugLog("Fixing shaders on new tile sprite definitions", 2);
    foreach (Material mat in this._tileset.materials)
    {
      if (this._aoMaterials.Contains(mat))
        continue; // keep shaders on the ambient occlusion materials
      // mat.shader = ShaderCache.Acquire("Brave/LitTk2dCustomFalloff"); // NOTE: some materials use this, but putting it on walls makes them disappear sometimes
      mat.shader = ShaderCache.Acquire("Brave/LitTk2dCustomFalloffCutout"); // HACK: this isn't right, but most walls use it and it works well enough for now to make progress
    }
    this._tileset.materialIdsValid = false;
    this._tileset.InitMaterialIds();

    // validate floor patterns and carpet grids
    DebugLog($"Validating {this._floorPatterns.Count} floor patterns and {this._carpets.Count} carpets", 2);
    foreach (TileIndexGrid floorPattern in this._floorPatterns)
      floorPattern.EnsureValid(); // everything needs at least one index, so add -1 to everything that doesn't have it
    foreach (TileIndexGrid carpet in this._carpets)
      carpet.EnsureValid(); // everything needs at least one index, so add -1 to everything that doesn't have it

    // fix up DungeonMaterials
    foreach (DungeonMaterial dm in this._allMaterials)
    {
      // sanity check topsMatchBottoms isn't set for facewall grids with non-matching top and bottom indices
      FixTopsMatchBottoms(dm);
    }

    // mark the FloorPlanner as assembled, clear the active FloorPlanner, and return
    this._assembled = true;
    _ActiveFP = null;
    DebugLog($"FloorPlan assembly complete!", 1);
    return this;
  }

  /// <summary>Returns the corresponding prefab name for a given vanilla Gungeon tileset.</summary>
  public static string PrefabNameForTileset(ValidTilesets tileset)
  {
    return tileset switch {
      ValidTilesets.CASTLEGEON    => "Base_Castle",
      ValidTilesets.GUNGEON       => "Base_Gungeon",
      ValidTilesets.MINEGEON      => "Base_Mines",
      ValidTilesets.CATACOMBGEON  => "Base_Catacombs",
      ValidTilesets.FORGEGEON     => "Base_Forge",
      ValidTilesets.SEWERGEON     => "Base_Sewer",
      ValidTilesets.CATHEDRALGEON => "Base_Cathedral",
      ValidTilesets.RATGEON       => "Base_ResourcefulRat",
      ValidTilesets.OFFICEGEON    => "Base_Nakatomi",
      ValidTilesets.HELLGEON      => "Base_BulletHell",
      _ => throw new ArgumentException($"PrefabNameForTileset() does not support {tileset}"),
    };
  }

  /// <summary>Returns the corresponding Dungeon for a given vanilla Gungeon tileset.</summary>
  public static Dungeon DungeonForTileset(ValidTilesets tileset)
  {
    return DungeonDatabase.GetOrLoadByName(PrefabNameForTileset(tileset));
  }

  /// <summary>Gets an indexed DungeonMaterial (room visual subtype) in a vanilla floor's list of roomMaterialDefinitions</summary>
  public static DungeonMaterial MaterialForDungeon(ValidTilesets tileset, int index)
  {
    Dungeon dungeon = DungeonForTileset(tileset);
    if (index >= 0 && index < dungeon.roomMaterialDefinitions.Length)
      return dungeon.roomMaterialDefinitions[index];
    ETGModConsole.Log($"room material definition {index} is invalid for tileset {tileset} (valid values are 0 to {dungeon.roomMaterialDefinitions.Length - 1})");
    return null;
  }

  /// <summary>Sets the debug logging level. Options are 0 (off), 1 (normal, useful info), 2 (thorough, less generally info), or 3 (extreme information overload for tracking really nasty bugs)</summary>
  public FloorPlanner SetDebugLevel(int level)
  {
    this._debugLevel = level;
    DebugLog($"Setting debug level to {level}", 1);
    return this;
  }

  /// <summary>
  /// Most tk2dSpriteCollectionDatas are set up such that each sprite gets its own Material that's effectively identical to all the other sprites.
  /// FloorPlanner, by default, unifies all sprite materials into a single material upon calling Assemble().
  /// Invoking this function prevents that from happening and lets all materials remain untouched.
  /// This can break certain animated tiles with animated neighbors, as Gungeon's checks in TilemapAnimatorTileManager look for matching materials.
  /// </summary>
  public FloorPlanner DontUnifyMaterials()
  {
    this._unifyMaterials = false;
    return this;
  }

  /// <summary>Set the currently active sprite collection we're pulling sprites for building tiles from.</summary>
  public FloorPlanner UsingCollection(tk2dSpriteCollectionData collection)
  {
    this._setupCollection = collection;
    DebugLog($"Setting active sprite collection to {collection.name}", 1);
    return this;
  }

  /// <summary>Select one or more visual subtype indices on which to add tiles for. With no indices passed, selects all visual subtypes.</summary>
  public FloorPlanner SelectVisualSubtypes(params int[] indices)
  {
    this._activeMaterials.Clear();
    if (indices != null && indices.Length > 0)
    {
      int numMaterials = this._allMaterials.Length;
      foreach (int matId in indices)
      {
        if (matId > 0 && matId < numMaterials)
          this._activeMaterials.Add(this._allMaterials[matId]);
        else
          DebugWarn($"attempted to select invalid visual subtype {matId}");
      }
    }
    if (this._activeMaterials.Count == 0)
    {
      foreach (DungeonMaterial dm in this._allMaterials)
        this._activeMaterials.Add(dm);
    }
    DebugLog($"Selecting visual subtypes {this._allMaterials}", 1);
    return this;
  }

  /// <summary>Determines whether carpets cover the entire floor (true) or just the main section (false).</summary>
  public FloorPlanner SetCarpetIsMainFloor(bool val)
  {
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      DebugLog($"Selecting carpetIsMainFloor == {val} on material {this._allMaterials.IndexOf(dm)} == {dm.name}", 2);
      dm.carpetIsMainFloor = val;
    }
    return this;
  }

  /// <summary>Set the density at which 2x2 and 3x3 floor squares (patterns) are placed.</summary>
  public FloorPlanner SetBigFloorDensity(float val)
  {
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      DebugLog($"Selecting floorSquareDensity == {val} on material {this._allMaterials.IndexOf(dm)} == {dm.name}", 2);
      dm.floorSquareDensity = val;
    }
    return this;
  }

  /// <summary>Creates a new set of big floor tiles (floorSquares) to be used with all currently-active DungeonMaterials (room visual subtypes).</summary>
  public FloorPlanner CreateNewBigFloor()
  {
    this._currentFloorPattern = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
    this._floorPatterns.Add(this._currentFloorPattern);
    DebugLog($"Creating new big floor", 2);
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      DebugLog($"Added new big floor to {this._allMaterials.IndexOf(dm)} == {dm.name}", 2);
      int oldLength = dm.floorSquares.Length;
      Array.Resize(ref dm.floorSquares, oldLength + 1);
      dm.floorSquares[oldLength] = this._currentFloorPattern;
    }
    return this;
  }

  /// <summary>Creates a new set of carpet tiles to be used with all currently-active DungeonMaterials (room visual subtypes).</summary>
  public FloorPlanner CreateNewCarpet()
  {
    this._currentCarpet = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
    this._carpets.Add(this._currentCarpet);
    DebugLog($"Creating new big carpet", 2);
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      DebugLog($"Added new carpet to {this._allMaterials.IndexOf(dm)} == {dm.name}", 2);
      int oldLength = dm.carpetGrids.Length;
      Array.Resize(ref dm.carpetGrids, oldLength + 1);
      dm.carpetGrids[oldLength] = this._currentCarpet;
    }
    return this;
  }

  /// <summary>Creates a new facewall grid to be used with all currently-active DungeonMaterials (room visual subtypes). A sane default grid will be created if the passed definition it's null.</summary>
  public FloorPlanner CreateNewFaceWall(FacewallIndexGridDefinition figd = null)
  {
    this._currentFacewall = figd ?? new();
    if (this._currentFacewall.grid == null)
      this._currentFacewall.grid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
    this._facewalls.Add(this._currentFacewall);
    DebugLog($"Creating new face wall grid", 2);
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      DebugLog($"Added new face wall grid to {this._allMaterials.IndexOf(dm)} == {dm.name}", 2);
      int oldLength = dm.facewallGrids.Length;
      Array.Resize(ref dm.facewallGrids, oldLength + 1);
      dm.facewallGrids[oldLength] = this._currentFacewall;
      dm.usesFacewallGrids = true;
    }
    return this;
  }

  /// <summary>
  /// Special function for adding a tile to a specific TileIndexList in each active DungeonMaterial.
  /// Takes a callback function that passes an active DungeonMaterial and is expected to return one of that material's TileIndexLists.
  /// Useful in case none of the current AddXXX() functions target the desired tiles.
  /// </summary>
  public FloorPlanner RawAddTile(string sprite, Func<DungeonMaterial, TileIndexList> cb, FPData data = null)
  {
    data ??= new();
    data.rawCallback = cb;
    AddTile(sprite, FPTile.RAW, data);
    return this;
  }

  /*
    the remaining functions below are just various flavors of adding individual tiles to currently active visual subtypes / DungeonMaterials.
     they could be documented, but they all function in effectively the same way, with the only meaningful differences being the type
     of tile they operate on, which is part of the function name itself.

    the first argument to each of the below functions is the name of a tk2dSpriteDefinition in the currently-active tk2dSpriteCollectionData,
     as set by UsingCollection(). calling any of the below functions multiple times adds tiles as variants for a specific tile type.

    the second argument to each of the below functions is an optional FPData struct, which carries additional metadata for setting up
     animated tiles, tiles with neighbor dependencies, weighted tile variants, etc.

    each of the below functions operates on a single type of tile at a time, with the exception of functions ending with "All"
     (e.g., "AddPitWallHighAll()"), which set multiple tiles at once for convenience
  */

  public FloorPlanner AddFloor(string sprite, FPData data = null)                          => AddTile(sprite, FPTile.FLOOR, data);

  public FloorPlanner AddWallTop(string sprite, FPData data = null)                        => AddTile(sprite, FPTile.WALL_TOP, data);
  public FloorPlanner AddWallBottom(string sprite, FPData data = null)                     => AddTile(sprite, FPTile.WALL_BOTTOM, data);
  public FloorPlanner AddWallBottomLeft(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.WALL_BOTTOM_LEFT, data);
  public FloorPlanner AddWallBottomRight(string sprite, FPData data = null)                => AddTile(sprite, FPTile.WALL_BOTTOM_RIGHT, data);
  public FloorPlanner AddWallBottomBoth(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.WALL_BOTTOM_BOTH, data);
  public FloorPlanner AddWallEdgeTopLeft(string sprite, FPData data = null)                => AddTile(sprite, FPTile.WALL_EDGE_TOP_LEFT, data);
  public FloorPlanner AddWallEdgeTopRight(string sprite, FPData data = null)               => AddTile(sprite, FPTile.WALL_EDGE_TOP_RIGHT, data);
  public FloorPlanner AddWallEdgeBottomLeft(string sprite, FPData data = null)             => AddTile(sprite, FPTile.WALL_EDGE_BOTTOM_LEFT, data);
  public FloorPlanner AddWallEdgeBottomRight(string sprite, FPData data = null)            => AddTile(sprite, FPTile.WALL_EDGE_BOTTOM_RIGHT, data);

  public FloorPlanner AddCeilingCenter(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.CEILING_CENTER, data);
  public FloorPlanner AddCeilingBottom(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.CEILING_BOTTOM, data);
  public FloorPlanner AddCeilingLeft(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.CEILING_LEFT, data);
  public FloorPlanner AddCeilingRight(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.CEILING_RIGHT, data);
  public FloorPlanner AddCeilingTop(string sprite, FPData data = null)                     => AddTile(sprite, FPTile.CEILING_TOP, data);
  public FloorPlanner AddCeilingBottomLeft(string sprite, FPData data = null)              => AddTile(sprite, FPTile.CEILING_BOTTOM_LEFT, data);
  public FloorPlanner AddCeilingBottomRight(string sprite, FPData data = null)             => AddTile(sprite, FPTile.CEILING_BOTTOM_RIGHT, data);
  public FloorPlanner AddCeilingTopLeft(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.CEILING_TOP_LEFT, data);
  public FloorPlanner AddCeilingTopRight(string sprite, FPData data = null)                => AddTile(sprite, FPTile.CEILING_TOP_RIGHT, data);
  public FloorPlanner AddCeilingInnerBottomLeft(string sprite, FPData data = null)         => AddTile(sprite, FPTile.CEILING_INNER_BOTTOM_LEFT, data);
  public FloorPlanner AddCeilingInnerBottomRight(string sprite, FPData data = null)        => AddTile(sprite, FPTile.CEILING_INNER_BOTTOM_RIGHT, data);
  public FloorPlanner AddCeilingInnerTopLeft(string sprite, FPData data = null)            => AddTile(sprite, FPTile.CEILING_INNER_TOP_LEFT, data);
  public FloorPlanner AddCeilingInnerTopRight(string sprite, FPData data = null)           => AddTile(sprite, FPTile.CEILING_INNER_TOP_RIGHT, data);
  public FloorPlanner AddCeilingJointTopLeft(string sprite, FPData data = null)            => AddTile(sprite, FPTile.CEILING_JOINT_TOP_LEFT, data);
  public FloorPlanner AddCeilingJointTopRight(string sprite, FPData data = null)           => AddTile(sprite, FPTile.CEILING_JOINT_TOP_RIGHT, data);
  public FloorPlanner AddCeilingJointBottomLeft(string sprite, FPData data = null)         => AddTile(sprite, FPTile.CEILING_JOINT_BOTTOM_LEFT, data);
  public FloorPlanner AddCeilingJointBottomRight(string sprite, FPData data = null)        => AddTile(sprite, FPTile.CEILING_JOINT_BOTTOM_RIGHT, data);
  public FloorPlanner AddCeilingCapLeft(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.CEILING_CAP_LEFT, data);
  public FloorPlanner AddCeilingCapRight(string sprite, FPData data = null)                => AddTile(sprite, FPTile.CEILING_CAP_RIGHT, data);
  public FloorPlanner AddCeilingCapTop(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.CEILING_CAP_TOP, data);
  public FloorPlanner AddCeilingCapBottom(string sprite, FPData data = null)               => AddTile(sprite, FPTile.CEILING_CAP_BOTTOM, data);
  public FloorPlanner AddCeilingJunction(string sprite, FPData data = null)                => AddTile(sprite, FPTile.CEILING_JUNCTION, data);
  public FloorPlanner AddCeilingAllSides(string sprite, FPData data = null)                => AddTile(sprite, FPTile.CEILING_ALL_SIDES, data);
  public FloorPlanner AddCeilingHorizontal(string sprite, FPData data = null)              => AddTile(sprite, FPTile.CEILING_HORIZONTAL, data);
  public FloorPlanner AddCeilingVertical(string sprite, FPData data = null)                => AddTile(sprite, FPTile.CEILING_VERTICAL, data);

  public FloorPlanner AddPitWallHighAll(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.PIT_WALL_HIGH_ALL, data);
  public FloorPlanner AddPitWallHigh(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.PIT_WALL_HIGH, data);
  public FloorPlanner AddPitWallLow(string sprite, FPData data = null)                     => AddTile(sprite, FPTile.PIT_WALL_LOW, data);
  public FloorPlanner AddPitFloorHigh(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.PIT_FLOOR_HIGH, data);
  public FloorPlanner AddPitFloorLow(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.PIT_FLOOR_LOW, data);

  public FloorPlanner AddFloorBorderRight(string sprite, FPData data = null)               => AddTile(sprite, FPTile.FLOOR_BORDER_RIGHT, data);
  public FloorPlanner AddFloorBorderLeft(string sprite, FPData data = null)                => AddTile(sprite, FPTile.FLOOR_BORDER_LEFT, data);
  public FloorPlanner AddFloorBorderTop(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.FLOOR_BORDER_TOP, data);
  public FloorPlanner AddFloorBorderBottom(string sprite, FPData data = null)              => AddTile(sprite, FPTile.FLOOR_BORDER_BOTTOM, data);
  public FloorPlanner AddFloorBorderTopRight(string sprite, FPData data = null)            => AddTile(sprite, FPTile.FLOOR_BORDER_TOP_RIGHT, data);
  public FloorPlanner AddFloorBorderTopLeft(string sprite, FPData data = null)             => AddTile(sprite, FPTile.FLOOR_BORDER_TOP_LEFT, data);
  public FloorPlanner AddFloorBorderBottomRight(string sprite, FPData data = null)         => AddTile(sprite, FPTile.FLOOR_BORDER_BOTTOM_RIGHT, data);
  public FloorPlanner AddFloorBorderBottomLeft(string sprite, FPData data = null)          => AddTile(sprite, FPTile.FLOOR_BORDER_BOTTOM_LEFT, data);
  public FloorPlanner AddFloorBorderInnerTopRight(string sprite, FPData data = null)       => AddTile(sprite, FPTile.FLOOR_BORDER_INNER_TOP_RIGHT, data);
  public FloorPlanner AddFloorBorderInnerTopLeft(string sprite, FPData data = null)        => AddTile(sprite, FPTile.FLOOR_BORDER_INNER_TOP_LEFT, data);
  public FloorPlanner AddFloorBorderInnerBottomRight(string sprite, FPData data = null)    => AddTile(sprite, FPTile.FLOOR_BORDER_INNER_BOTTOM_RIGHT, data);
  public FloorPlanner AddFloorBorderInnerBottomLeft(string sprite, FPData data = null)     => AddTile(sprite, FPTile.FLOOR_BORDER_INNER_BOTTOM_LEFT, data);

  public FloorPlanner AddPitBorderRight(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.PIT_BORDER_RIGHT, data);
  public FloorPlanner AddPitBorderLeft(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.PIT_BORDER_LEFT, data);
  public FloorPlanner AddPitBorderTop(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.PIT_BORDER_TOP, data);
  public FloorPlanner AddPitBorderBottom(string sprite, FPData data = null)                => AddTile(sprite, FPTile.PIT_BORDER_BOTTOM, data);
  public FloorPlanner AddPitBorderTopRight(string sprite, FPData data = null)              => AddTile(sprite, FPTile.PIT_BORDER_TOP_RIGHT, data);
  public FloorPlanner AddPitBorderTopLeft(string sprite, FPData data = null)               => AddTile(sprite, FPTile.PIT_BORDER_TOP_LEFT, data);
  public FloorPlanner AddPitBorderBottomRight(string sprite, FPData data = null)           => AddTile(sprite, FPTile.PIT_BORDER_BOTTOM_RIGHT, data);
  public FloorPlanner AddPitBorderBottomLeft(string sprite, FPData data = null)            => AddTile(sprite, FPTile.PIT_BORDER_BOTTOM_LEFT, data);
  public FloorPlanner AddPitBorderInnerTopRight(string sprite, FPData data = null)         => AddTile(sprite, FPTile.PIT_BORDER_INNER_TOP_RIGHT, data);
  public FloorPlanner AddPitBorderInnerTopLeft(string sprite, FPData data = null)          => AddTile(sprite, FPTile.PIT_BORDER_INNER_TOP_LEFT, data);
  public FloorPlanner AddPitBorderInnerBottomRight(string sprite, FPData data = null)      => AddTile(sprite, FPTile.PIT_BORDER_INNER_BOTTOM_RIGHT, data);
  public FloorPlanner AddPitBorderInnerBottomLeft(string sprite, FPData data = null)       => AddTile(sprite, FPTile.PIT_BORDER_INNER_BOTTOM_LEFT, data);

  public FloorPlanner AddPitOverhangRight(string sprite, FPData data = null)               => AddTile(sprite, FPTile.PIT_OVERHANG_RIGHT, data);
  public FloorPlanner AddPitOverhangLeft(string sprite, FPData data = null)                => AddTile(sprite, FPTile.PIT_OVERHANG_LEFT, data);
  public FloorPlanner AddPitOverhangTop(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.PIT_OVERHANG_TOP, data);
  public FloorPlanner AddPitOverhangBottom(string sprite, FPData data = null)              => AddTile(sprite, FPTile.PIT_OVERHANG_BOTTOM, data);
  public FloorPlanner AddPitOverhangTopRight(string sprite, FPData data = null)            => AddTile(sprite, FPTile.PIT_OVERHANG_TOP_RIGHT, data);
  public FloorPlanner AddPitOverhangTopLeft(string sprite, FPData data = null)             => AddTile(sprite, FPTile.PIT_OVERHANG_TOP_LEFT, data);
  public FloorPlanner AddPitOverhangBottomRight(string sprite, FPData data = null)         => AddTile(sprite, FPTile.PIT_OVERHANG_BOTTOM_RIGHT, data);
  public FloorPlanner AddPitOverhangBottomLeft(string sprite, FPData data = null)          => AddTile(sprite, FPTile.PIT_OVERHANG_BOTTOM_LEFT, data);
  public FloorPlanner AddPitOverhangInnerTopRight(string sprite, FPData data = null)       => AddTile(sprite, FPTile.PIT_OVERHANG_INNER_TOP_RIGHT, data);
  public FloorPlanner AddPitOverhangInnerTopLeft(string sprite, FPData data = null)        => AddTile(sprite, FPTile.PIT_OVERHANG_INNER_TOP_LEFT, data);
  public FloorPlanner AddPitOverhangInnerBottomRight(string sprite, FPData data = null)    => AddTile(sprite, FPTile.PIT_OVERHANG_INNER_BOTTOM_RIGHT, data);
  public FloorPlanner AddPitOverhangInnerBottomLeft(string sprite, FPData data = null)     => AddTile(sprite, FPTile.PIT_OVERHANG_INNER_BOTTOM_LEFT, data);

  public FloorPlanner AddFaceWallTop(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.FACE_WALL_TOP, data);
  public FloorPlanner AddFaceWallBottom(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.FACE_WALL_BOTTOM, data);

  public FloorPlanner AddCarpetCenter(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.CARPET_CENTER, data);
  public FloorPlanner AddCarpetRight(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.CARPET_RIGHT, data);
  public FloorPlanner AddCarpetLeft(string sprite, FPData data = null)                     => AddTile(sprite, FPTile.CARPET_LEFT, data);
  public FloorPlanner AddCarpetTop(string sprite, FPData data = null)                      => AddTile(sprite, FPTile.CARPET_TOP, data);
  public FloorPlanner AddCarpetBottom(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.CARPET_BOTTOM, data);
  public FloorPlanner AddCarpetTopRight(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.CARPET_TOP_RIGHT, data);
  public FloorPlanner AddCarpetTopLeft(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.CARPET_TOP_LEFT, data);
  public FloorPlanner AddCarpetBottomRight(string sprite, FPData data = null)              => AddTile(sprite, FPTile.CARPET_BOTTOM_RIGHT, data);
  public FloorPlanner AddCarpetBottomLeft(string sprite, FPData data = null)               => AddTile(sprite, FPTile.CARPET_BOTTOM_LEFT, data);
  public FloorPlanner AddCarpetInnerTopRight(string sprite, FPData data = null)            => AddTile(sprite, FPTile.CARPET_INNER_TOP_RIGHT, data);
  public FloorPlanner AddCarpetInnerTopLeft(string sprite, FPData data = null)             => AddTile(sprite, FPTile.CARPET_INNER_TOP_LEFT, data);
  public FloorPlanner AddCarpetInnerBottomRight(string sprite, FPData data = null)         => AddTile(sprite, FPTile.CARPET_INNER_BOTTOM_RIGHT, data);
  public FloorPlanner AddCarpetInnerBottomLeft(string sprite, FPData data = null)          => AddTile(sprite, FPTile.CARPET_INNER_BOTTOM_LEFT, data);

  public FloorPlanner AddBigFloorCenter(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.BIG_FLOOR_CENTER, data);
  public FloorPlanner AddBigFloorRight(string sprite, FPData data = null)                  => AddTile(sprite, FPTile.BIG_FLOOR_RIGHT, data);
  public FloorPlanner AddBigFloorLeft(string sprite, FPData data = null)                   => AddTile(sprite, FPTile.BIG_FLOOR_LEFT, data);
  public FloorPlanner AddBigFloorTop(string sprite, FPData data = null)                    => AddTile(sprite, FPTile.BIG_FLOOR_TOP, data);
  public FloorPlanner AddBigFloorBottom(string sprite, FPData data = null)                 => AddTile(sprite, FPTile.BIG_FLOOR_BOTTOM, data);
  public FloorPlanner AddBigFloorTopRight(string sprite, FPData data = null)               => AddTile(sprite, FPTile.BIG_FLOOR_TOP_RIGHT, data);
  public FloorPlanner AddBigFloorTopLeft(string sprite, FPData data = null)                => AddTile(sprite, FPTile.BIG_FLOOR_TOP_LEFT, data);
  public FloorPlanner AddBigFloorBottomRight(string sprite, FPData data = null)            => AddTile(sprite, FPTile.BIG_FLOOR_BOTTOM_RIGHT, data);
  public FloorPlanner AddBigFloorBottomLeft(string sprite, FPData data = null)             => AddTile(sprite, FPTile.BIG_FLOOR_BOTTOM_LEFT, data);
}

// public helpers
public static partial class FloorPlannerHelpers
{
  /// <summary>Set up a Dungeon's tileset with the given assembled FloorPlanner</summary>
  public static void SetFloorPlan(this Dungeon dungeon, FloorPlanner fp)
  {
    if (fp == null || !fp._assembled)
    {
      fp.DebugWarn("attempted to use an unassembled FloorPlan, don't do that!");
      return;
    }
    dungeon.tileIndices = fp._tileIndices;
    dungeon.roomMaterialDefinitions = fp._allMaterials;
  }
}

// private API
public partial class FloorPlanner
{
  /// <summary>Internal enum used for tracking which types of tiles have been processed so far and how to process them.</summary>
  private enum FPTile
  {
    FLOOR,
    WALL_TOP,
    WALL_BOTTOM,
    WALL_BOTTOM_LEFT,
    WALL_BOTTOM_RIGHT,
    WALL_BOTTOM_BOTH,
    WALL_EDGE_TOP_LEFT,
    WALL_EDGE_TOP_RIGHT,
    WALL_EDGE_BOTTOM_LEFT,
    WALL_EDGE_BOTTOM_RIGHT,
    CEILING_CENTER,
    CEILING_BOTTOM,
    CEILING_LEFT,
    CEILING_RIGHT,
    CEILING_TOP,
    CEILING_BOTTOM_LEFT,
    CEILING_BOTTOM_RIGHT,
    CEILING_TOP_LEFT,
    CEILING_TOP_RIGHT,
    CEILING_INNER_BOTTOM_LEFT,
    CEILING_INNER_BOTTOM_RIGHT,
    CEILING_INNER_TOP_LEFT,
    CEILING_INNER_TOP_RIGHT,
    CEILING_JOINT_TOP_LEFT,
    CEILING_JOINT_TOP_RIGHT,
    CEILING_JOINT_BOTTOM_LEFT,
    CEILING_JOINT_BOTTOM_RIGHT,
    CEILING_CAP_LEFT,
    CEILING_CAP_RIGHT,
    CEILING_CAP_TOP,
    CEILING_CAP_BOTTOM,
    CEILING_JUNCTION,
    CEILING_ALL_SIDES,
    CEILING_HORIZONTAL,
    CEILING_VERTICAL,
    PIT_WALL_HIGH_ALL,
    PIT_WALL_HIGH,
    PIT_WALL_LOW,
    PIT_FLOOR_HIGH,
    PIT_FLOOR_LOW,
    FLOOR_BORDER_RIGHT,
    FLOOR_BORDER_LEFT,
    FLOOR_BORDER_TOP,
    FLOOR_BORDER_BOTTOM,
    FLOOR_BORDER_TOP_RIGHT,
    FLOOR_BORDER_TOP_LEFT,
    FLOOR_BORDER_BOTTOM_RIGHT,
    FLOOR_BORDER_BOTTOM_LEFT,
    FLOOR_BORDER_INNER_TOP_RIGHT,
    FLOOR_BORDER_INNER_TOP_LEFT,
    FLOOR_BORDER_INNER_BOTTOM_RIGHT,
    FLOOR_BORDER_INNER_BOTTOM_LEFT,
    PIT_BORDER_RIGHT,
    PIT_BORDER_LEFT,
    PIT_BORDER_TOP,
    PIT_BORDER_BOTTOM,
    PIT_BORDER_TOP_RIGHT,
    PIT_BORDER_TOP_LEFT,
    PIT_BORDER_BOTTOM_RIGHT,
    PIT_BORDER_BOTTOM_LEFT,
    PIT_BORDER_INNER_TOP_RIGHT,
    PIT_BORDER_INNER_TOP_LEFT,
    PIT_BORDER_INNER_BOTTOM_RIGHT,
    PIT_BORDER_INNER_BOTTOM_LEFT,
    PIT_OVERHANG_RIGHT,
    PIT_OVERHANG_LEFT,
    PIT_OVERHANG_TOP,
    PIT_OVERHANG_BOTTOM,
    PIT_OVERHANG_TOP_RIGHT,
    PIT_OVERHANG_TOP_LEFT,
    PIT_OVERHANG_BOTTOM_RIGHT,
    PIT_OVERHANG_BOTTOM_LEFT,
    PIT_OVERHANG_INNER_TOP_RIGHT,
    PIT_OVERHANG_INNER_TOP_LEFT,
    PIT_OVERHANG_INNER_BOTTOM_RIGHT,
    PIT_OVERHANG_INNER_BOTTOM_LEFT,
    FACE_WALL_TOP,
    FACE_WALL_BOTTOM,
    CARPET_CENTER,
    CARPET_RIGHT,
    CARPET_LEFT,
    CARPET_TOP,
    CARPET_BOTTOM,
    CARPET_TOP_RIGHT,
    CARPET_TOP_LEFT,
    CARPET_BOTTOM_RIGHT,
    CARPET_BOTTOM_LEFT,
    CARPET_INNER_TOP_RIGHT,
    CARPET_INNER_TOP_LEFT,
    CARPET_INNER_BOTTOM_RIGHT,
    CARPET_INNER_BOTTOM_LEFT,
    BIG_FLOOR_CENTER,
    BIG_FLOOR_RIGHT,
    BIG_FLOOR_LEFT,
    BIG_FLOOR_TOP,
    BIG_FLOOR_BOTTOM,
    BIG_FLOOR_TOP_RIGHT,
    BIG_FLOOR_TOP_LEFT,
    BIG_FLOOR_BOTTOM_RIGHT,
    BIG_FLOOR_BOTTOM_LEFT,
    RAW, // special value indicating we have a raw callback function to select a specific grid from the DungeonMaterial
    LAST,                       //
  }

  /// <summary>Internal structure for processing various FPTile types either at the TileIndices level or at the DungeonMaterial level.</summary>
  internal struct TileProcessor
  {
    public Action<int, bool> processor;
    public Action<int, DungeonMaterial, bool> materialProcessor;

    public TileProcessor(
      Action<int, bool> processor = null,
      Action<int, DungeonMaterial, bool> materialProcessor = null)
    {
      this.processor         = processor;
      this.materialProcessor = materialProcessor;
    }
  }

  /// <summary>An internal list of TileProcessors for each valid FPTile type.</summary>
  private static readonly TileProcessor[] _TileProcessors = InitTileProcessors();

  /// <summary>The standard set of collider vertices used by all valid tiles.</summary>
  private static readonly Vector3[] _StandardTileColliderVertices = new Vector3[] {
    new Vector3(0f, 1f, -1f),
    new Vector3(0f, 1f, 1f),
    new Vector3(0f, 0f, -1f),
    new Vector3(0f, 0f, 1f),
    new Vector3(1f, 0f, -1f),
    new Vector3(1f, 0f, 1f),
    new Vector3(1f, 1f, -1f),
    new Vector3(1f, 1f, 1f)
  };

  /// <summary>Tile types that do not count as walls.</summary>
  private static readonly FPTile[] _NonWalls = [
    FPTile.FLOOR,
    FPTile.PIT_WALL_HIGH_ALL,
    FPTile.PIT_WALL_HIGH,
    FPTile.PIT_WALL_LOW,
    FPTile.PIT_FLOOR_HIGH,
    FPTile.PIT_FLOOR_LOW,
  ];

  /// <summary>Tile types that count as low walls, which block players and enemies, but not bullets.</summary>
  private static readonly FPTile[] _LowWalls = [
    FPTile.FACE_WALL_BOTTOM,
    FPTile.WALL_EDGE_BOTTOM_LEFT,
    FPTile.WALL_EDGE_BOTTOM_RIGHT,
  ];

  /// <summary>The currently active FloorPlanner. Attempting to modify an inactive or already-assembler FloorPlanner is undefined behavior.</summary>
  private static FloorPlanner _ActiveFP = null;

  /// <summary>A custom set of TileIndices built and tracked by the FloorPlanner. Dungeons inherit these TileIndices via SetFloorPlan().</summary>
  internal TileIndices _tileIndices = null;
  /// <summary>A custom list of DungeonMaterials built and tracked by the FloorPlanner. Dungeons inherit these DungeonMaterials via SetFloorPlan().</summary>
  internal DungeonMaterial[] _allMaterials = null;
  /// <summary>Whether the FloorPlanner has been assembled via a call to Assemble(). The FloorPlanner can no longer be modified once assembled.</summary>
  internal bool _assembled = false;

  /// <summary>Accessor for _currentFloorPattern that raises an exception if it's invalid.</summary>
  private TileIndexGrid _FloorPattern => (_currentFloorPattern != null) ? _currentFloorPattern :
    throw new FieldAccessException("attempted to add a big floor tile without an active big floor");
  /// <summary>Accessor for _currentCarpet that raises an exception if it's invalid.</summary>
  private TileIndexGrid _Carpet => (_currentCarpet != null) ? _currentCarpet :
    throw new FieldAccessException("attempted to add a carpet tile without an active carpet");
  /// <summary>Accessor for _currentFacewall that raises an exception if it's invalid.</summary>
  private FacewallIndexGridDefinition _Facewall => (_currentFacewall != null) ? _currentFacewall :
    throw new FieldAccessException("attempted to add a facewall tile without an active facewall");

  private TilesetFlagType _processedFlags = 0;
  private bool[] _processedSpecialFlags = new bool[(int)FPTile.LAST];
  private tk2dSpriteCollectionData _tileset = null;
  private tk2dSpriteCollectionData _setupCollection = null;
  private HashSet<tk2dSpriteDefinition> _processedDefs = new();
  private int _nextDefIndex = 0;
  private List<tk2dSpriteDefinition> _pendingDefs = new();
  private List<DungeonMaterial> _activeMaterials = new();
  private List<Material> _aoMaterials = null;
  private List<TileIndexGrid> _floorPatterns = new();
  private TileIndexGrid _currentFloorPattern = null;
  private List<TileIndexGrid> _carpets = new();
  private TileIndexGrid _currentCarpet = null;
  private List<FacewallIndexGridDefinition> _facewalls = new();
  private FacewallIndexGridDefinition _currentFacewall = null;
  private bool _unifyMaterials = true;
  private int _debugLevel = 0;

  /// <summary>FloorPlanner's constructor is private, as FloorPlanner should only be constructed via FloorPlanner.Create()</summary>
  private FloorPlanner() { }

  /// <summary>Log a debug message if the current _debugLevel is high enough.</summary>
  internal void DebugLog(string s, int level)
  {
    if (this._debugLevel >= level)
      ETGModConsole.Log($"FloorPlanner: {s}");
  }

  /// <summary>Logs an important warning message regardless of debug settings.</summary>
  internal void DebugWarn(string s)
  {
    ETGModConsole.Log($"<color=#ffffaaff>FloorPlanner: {s}</color>");
  }

  /// <summary>Logs a critical failure error message regardless of debug settings.</summary>
  internal void DebugError(string s, Exception e)
  {
    ETGModConsole.Log($"<color=#ffaaaaff>FloorPlanner: {s}: {e.Message}</color>");
    if (this._debugLevel >= 3)
      foreach (string line in e.StackTrace.Split('\n'))
        ETGModConsole.Log(line);
  }

  private void PreprocessFloorPlan()
  {
    DebugLog("Preprocessing floor plan", 2);
    // clear out all animated tile, neighbor tile and attack point data
    this._tileset.SpriteIDsWithAttachPoints.Clear();
    this._tileset.SpriteDefinedAttachPoints.Clear();
    this._tileset.SpriteIDsWithNeighborDependencies.Clear();
    this._tileset.SpriteDefinedIndexNeighborDependencies.Clear();
    this._tileset.SpriteIDsWithAnimationSequences.Clear();
    this._tileset.SpriteDefinedAnimationSequences.Clear();

    // clear out global decal tiles
    // TODO: allow the use of these later, but they're just causing problems for now
    this._tileIndices.decalIndexGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

    // clear out global pattern tiles
    // TODO: allow the use of these later, but they're just causing problems for now
    this._tileIndices.patternIndexGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

    // clear out global edge decoration tiles
    // TODO: allow the use of these later, but they're just causing problems for now
    this._tileIndices.edgeDecorationTiles = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

    // clear out global second border tiles
    // TODO: allow the use of these later, but they're just causing problems for now
    this._tileIndices.globalSecondBorderTiles = [];

    // apply some per-material pre-processing
    foreach (DungeonMaterial dm in this._allMaterials)
    {
      // Clear out existing floor patterns
      dm.floorSquares = [];

      // Clear out floor borders
      dm.roomFloorBorderGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

      // Clear out pits
      dm.pitLayoutGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

      // Disable special Rat floor ceiling border grid
      // TODO: allow the use of these later, but they're just causing problems for now
      if (dm.roomCeilingBorderGrid != null && dm.roomCeilingBorderGrid.UsesRatChunkBorders)
      {
        DebugLog("Disabling UsesRatChunkBorders", 1);
        dm.roomCeilingBorderGrid.UsesRatChunkBorders = false;
      }

      // Clear out carpet data
      dm.supportsUpholstery = true; // as long as carpetGrids is an empty list that we add to, enabling carpets becomes automatic
      dm.carpetGrids = [];

      // Clear out facewall data
      dm.usesFacewallGrids = false; // false until a facewall is added to facewallGrids view CreateNewFaceWall()
      dm.facewallGrids = [];

      // Disable channel, lava, ice, decal, and pattern index grids for now
      // TODO: allow the use of these later, but they're just causing problems for now
      dm.supportsChannels = true; // as long as channelGrids is an empty list that we add to, enabling carpets becomes automatic
      dm.channelGrids = [];
      dm.supportsLavaOrLavalikeSquares = false; // game does not check if lavaGrids is empty, so this must be false until they're enabled
      dm.lavaGrids = [];
      dm.supportsIceSquares = false; // game does not check if iceGrids is empty, so this must be false until they're enabled
      dm.iceGrids = [];
      dm.usesDecalLayer = false; // game does not check if decalIndexGrid is empty, so this must be false until it's enabled
      dm.decalIndexGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
      dm.usesPatternLayer = false; // game does not check if patternIndexGrid is empty, so this must be false until it's enabled
      dm.patternIndexGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();

      // Force the pitBorderFlatGrid to be an external border and additionalPitBorderFlatGrid to be internal for consistency
      // (it's internal on Oubliette and Bullet Hell, and additionalPitBorderFlatGrid is used for the external border)
      dm.pitBorderFlatGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
      dm.pitBorderFlatGrid.PitBorderIsInternal = false;
      dm.additionalPitBorderFlatGrid = FloorPlannerHelpers.CreateEmptyTileIndexGrid();
      dm.additionalPitBorderFlatGrid.PitBorderIsInternal = true;

      // Replace invalid light stamp data (for vanilla DungeonMaterials, only needed for "Cathedral Light (Stained Glass)")
      if (dm.useLighting)
      {
        foreach (LightStampData lsd in dm.facewallLightStamps)
          if (lsd.objectReference == null)
          {
            DebugLog($"Restoring missing light stamp data to {dm.name}", 1);
            lsd.objectReference = SetupExoticObjects.BasicTorch;
          }
        foreach (LightStampData lsd in dm.sidewallLightStamps)
          if (lsd.objectReference == null)
          {
            DebugLog($"Restoring missing light stamp data to {dm.name}", 1);
            lsd.objectReference = SetupExoticObjects.BasicTorchSideLeft;
          }
      }
    }
  }

  /// <summary>In a perfect world, none of these fixes are necessary, but there are some really annoying quirks that elude a proper robust fix, so these fixes must be in place for now.</summary>
  private void ApplyTemporaryHackyFixesForThingsWeDontUnderstand()
  {
    // some of the ambient occlusion tiles on the Rat floor cause artifacting, so disable those
    if (this._tileIndices.tilesetId == ValidTilesets.RATGEON)
    {
      DebugLog($"Applying hacky AO fixes for RATGEON", 1);
      AOTileIndices aoTileIndices = this._tileIndices.aoTileIndices;
      Dungeon minesDungeonPrefab = DungeonDatabase.GetOrLoadByName("Base_Mines");
      Material saneAOMaterial = new Material(minesDungeonPrefab.tileIndices.dungeonCollection.spriteDefinitions[minesDungeonPrefab.tileIndices.aoTileIndices.AOFloorTileIndex].material);
      minesDungeonPrefab = null; // unload immediately to prevent issues with prefab staying loaded
      saneAOMaterial.mainTexture = this._tileset.spriteDefinitions[aoTileIndices.AOFloorTileIndex].material.mainTexture;
      this._aoMaterials.AddUnique(saneAOMaterial);
      int oldNumMats = this._tileset.materials.Length;
      Array.Resize(ref this._tileset.materials, oldNumMats + 1);
      this._tileset.materials[oldNumMats] = saneAOMaterial;
      tk2dSpriteDefinition[] defs = this._tileset.spriteDefinitions;
      foreach (int aoIndex in aoTileIndices.GetIndices())
        if (aoIndex >= 0)
          defs[aoIndex].material = defs[aoIndex].materialInst = saneAOMaterial;
    }

    // all of the ambient occlusion tiles on the R&G floor cause artifacting, so disable those entirely (they are unnoticeable anyway due to the lighting)
    if (this._tileIndices.tilesetId == ValidTilesets.OFFICEGEON)
    {
      DebugLog($"Applying hacky AO fixes for OFFICEGEON", 1);
      this._tileIndices.aoTileIndices.SetAllIndices(-1);
    }
  }

  private tk2dSpriteCollectionData CreateBasicTileset(TileIndices tileIndices)
  {
    DebugLog($"Cloning {tileIndices.tilesetId} base tileset for floor", 1);
    tk2dSpriteCollectionData origCollection = tileIndices.dungeonCollection;
    GameObject newCollectionObject = new GameObject();
    UnityEngine.Object.DontDestroyOnLoad(newCollectionObject);
    tk2dSpriteCollectionData newCollection =
      SpriteBuilder.ConstructCollection(newCollectionObject, $"{tileIndices.tilesetId}_clone_tile_collection"); // TODO: needs a better name

    // collect unique materials used by ambient occlusion tiles
    DebugLog($"Collecting ambient occlusion materials", 2);
    tk2dSpriteDefinition[] originalDefs = origCollection.spriteDefinitions;
    this._aoMaterials = new();
    foreach (int index in tileIndices.aoTileIndices.GetIndices())
      if (index >= 0)
        this._aoMaterials.AddUnique(originalDefs[index].material);

    // swap out all of the tileset's materials for duplicates of those materials
    DebugLog($"Cloning materials from reference tileset", 2);
    Material defaultMaterial = null;
    Material[] originalMats = origCollection.materials;
    int numMats = originalMats.Length;
    newCollection.materials = new Material[numMats];
    for (int i = 0; i < numMats; ++i)
    {
      if (originalMats[i] == null) // can happen with, e.g., Keep of the Lead Lord
      {
        if (defaultMaterial == null) // shouldn't ever happen
        {
          DebugWarn("failed to get default material for the floor's sprite collection, this should never be possible");
          return null;
        }
        newCollection.materials[i] = new(defaultMaterial);
        continue;
      }
      newCollection.materials[i] = new(originalMats[i]);
      if (this._aoMaterials.Contains(originalMats[i]))
        this._aoMaterials.AddUnique(newCollection.materials[i]); // register the new material as an AO material if the old material was also used for AO
      else if (defaultMaterial == null)
        defaultMaterial = newCollection.materials[i]; // determine the index of the default material not used for AO
    }

    // update the cloned sprite definitions to use the cloned materials
    DebugLog($"Updating cloned sprite definitions to use cloned materials", 2);
    int numDefs = originalDefs.Length;
    newCollection.spriteDefinitions = new tk2dSpriteDefinition[numDefs];
    for (int i = 0; i < numDefs; ++i)
    {
      tk2dSpriteDefinition newDef = newCollection.spriteDefinitions[i] = originalDefs[i].CopyDefinitionFrom();
      newDef.material = newDef.materialInst = newCollection.materials[newDef.materialId];
    }

    // refresh some collection internals
    DebugLog($"Refreshing sprite collection internal state", 2);
    newCollection.spriteNameLookupDict = null;
    newCollection.InitDictionary();
    newCollection.materialIdsValid = false;
    newCollection.InitMaterialIds();

    return newCollection;
  }

  private FloorPlanner AddTile(string spriteName, FPTile specialType, FPData extraData = null, bool isAnimFrame = false)
  {
    if (this._assembled)
    {
      DebugWarn("Attempting to modify an assembled FloorPlanner, don't do that!");
      return this;
    }
    if (_ActiveFP != this)
    {
      DebugWarn("Attempting to modify an inactive FloorPlanner, don't do that!");
      return this;
    }
    if (this._setupCollection == null)
    {
      DebugWarn("Attempting to add a tile without an active sprite collection, don't do that!");
      return this;
    }

    DebugLog($"Adding sprite {spriteName} as tile of type {specialType}", 2);
    tk2dSpriteDefinition def = this._setupCollection.GetSpriteDefinition(spriteName);
    if (def == null)
    {
      DebugWarn($" Failed to find sprite {spriteName} in collection {this._setupCollection.name}");
      return this;
    }

    // clear out all existing tileset usage flags for this definition if it's never been processed
    if (def.metadata == null)
    {
      DebugLog($" Metadata for {spriteName} was null, adding it", 2);
      def.metadata = new();
    }
    TilesetIndexMetadata metadata = def.metadata;
    if (this._processedDefs.Add(def))
    {
      metadata.type = 0;
      metadata.weight = extraData?.weight ?? 1.0f;
      metadata.usesAnimSequence = false;
      metadata.usesNeighborDependencies = false;
      metadata.usesPerTileVFX = false;
      metadata.dungeonRoomSubType = -1;
      metadata.secondRoomSubType = -1;
      metadata.thirdRoomSubType = -1;
      metadata.preventWallStamping = false;
    }

    // set up additional metadata needed for walls
    if (!_NonWalls.Contains(specialType))
    {
      bool lowerWall = _LowWalls.Contains(specialType);
      def.colliderType = tk2dSpriteDefinition.ColliderType.Box;
      def.collisionLayer = (lowerWall ? CollisionLayer.LowObstacle : CollisionLayer.HighObstacle);
      def.colliderVertices = _StandardTileColliderVertices;
    }
    else
    {
      def.colliderType = tk2dSpriteDefinition.ColliderType.None;
    }

    // add the pending definition to our list of pending defs
    this._pendingDefs.Add(def);

    // determine the eventual index for this tile in our sprite collection
    int index = this._nextDefIndex++;
    DebugLog($" Assigned id {index} to {spriteName}", 2);

    // at high debug levels, sanity check tile size / dimensions and print info about them if they're invalid
    if (this._debugLevel >= 3)
    {
      Vector2 size = 16f * def.untrimmedBoundsDataExtents.XY();
      Vector2 center = 16f * def.untrimmedBoundsDataCenter.XY();
      int w = (int)size.x;
      int h = (int)size.y;
      int cx = (int)center.x;
      int cy = (int)center.y;
      if (w != 16 || h != 16 || cx != 8 || cy != 8)
      {
        DebugWarn($"{spriteName} is unsuitable as a tile: valid tiles should be 16x16 pixels and centered at 8x8");
        DebugWarn($" {spriteName} is {w}x{h} pixels and centered at {cx}x{cy}");
      }
    }

    // sprites that are being added as part of animations or neighbors shouldn't be processed further
    if (!isAnimFrame)
    {
      // handle addition of the tile index to various places that require it
      int specialIndex = (int)specialType;
      TileProcessor tp = _TileProcessors[specialIndex];
      bool needsInit = !this._processedSpecialFlags[specialIndex];
      if (needsInit)
        DebugLog($" Initializing first tile of type {specialType}", 2);

      // update the metadata for the tile type
      if (specialType == FPTile.FLOOR)
        this.AddTileType(def, TilesetFlagType.FLOOR_TILE, needsInit);
      else if (specialType == FPTile.WALL_TOP)
        this.AddTileType(def, TilesetFlagType.FACEWALL_UPPER, needsInit);
      else if (specialType == FPTile.WALL_BOTTOM)
        this.AddTileType(def, TilesetFlagType.FACEWALL_LOWER, needsInit);
      else if (specialType == FPTile.WALL_EDGE_TOP_LEFT)
        this.AddTileType(def, TilesetFlagType.FACEWALL_UPPER_LEFTEDGE, needsInit);
      else if (specialType == FPTile.WALL_EDGE_TOP_RIGHT)
        this.AddTileType(def, TilesetFlagType.FACEWALL_UPPER_RIGHTEDGE, needsInit);
      else if (specialType == FPTile.WALL_EDGE_BOTTOM_LEFT)
        this.AddTileType(def, TilesetFlagType.FACEWALL_LOWER_LEFTEDGE, needsInit);
      else if (specialType == FPTile.WALL_EDGE_BOTTOM_RIGHT)
        this.AddTileType(def, TilesetFlagType.FACEWALL_LOWER_RIGHTEDGE, needsInit);

      if (specialType == FPTile.FACE_WALL_TOP)
        this.AddTileType(def, TilesetFlagType.FACEWALL_UPPER, needsInit);
      else if (specialType == FPTile.FACE_WALL_BOTTOM)
        this.AddTileType(def, TilesetFlagType.FACEWALL_LOWER, needsInit);

      // mark the tile type as processed for the future
      this._processedSpecialFlags[specialIndex] = true;

      try
      {
        // process the definition at the FloorPlanner level
        if (tp.processor != null)
          tp.processor(index, needsInit);

        // process the definition at the DungeonMaterial level
        if (tp.materialProcessor != null)
        {
          foreach (DungeonMaterial material in this._activeMaterials)
            tp.materialProcessor(index, material, needsInit);
        }

        // process any raw DungeonMaterial callbacks
        if (extraData != null && extraData.rawCallback != null)
        {
          var rawCallback = extraData.rawCallback;
          foreach (DungeonMaterial material in this._activeMaterials)
            rawCallback(material).AddUnique(index, extraData.weight, clearFirst: false);
        }
      }
      catch (Exception e)
      {
        DebugError($"Error processing tile {spriteName}", e);
        return this;
      }
    }

    // process extras
    if (extraData != null)
    {
      // process animation data
      if (extraData.animFrames != null && extraData.animFrames.Count > 0)
      {
        DebugLog($" Processing animation data for {spriteName}", 2);
        def.metadata.usesAnimSequence = true;
        SimpleTilesetAnimationSequence anim = this._tileset.NewAnimationSequence(index);
        anim.playstyle = extraData.loopType;
        anim.loopDelayMax = extraData.loopDelayMax;
        anim.loopDelayMin = extraData.loopDelayMin;
        anim.randomStartFrame = extraData.randomStartFrame;
        anim.entries.Add(new(){entryIndex = index, frameTime = 1f / extraData.fps});
        foreach (string frame in extraData.animFrames)
        {
          anim.entries.Add(new(){entryIndex = this._nextDefIndex, frameTime = 1f / extraData.fps});
          AddTile(frame, specialType, isAnimFrame: true);
        }
      }
      // process neighbor data
      // NOTE: only seems to work for face walls based on experimentation and reading gungeon's source code
      if (extraData.AnyNeighbors())
      {
        DebugLog($" Processing neighbor data for {spriteName}", 2);
        def.metadata.usesNeighborDependencies = true;
        List<IndexNeighborDependency> deps = this._tileset.NewDependencies(index);
        // if we're an animated facewall, and our north neighbor is also animated, we need to set that up
        FPData northAnimData = extraData.neighborNAnimFrames == null ? null : new (){ animFrames = extraData.neighborNAnimFrames };
        ProcessNeighbor(deps, DungeonData.Direction.NORTH,     extraData.neighborN,  specialType, northAnimData);
        ProcessNeighbor(deps, DungeonData.Direction.NORTHEAST, extraData.neighborNE, specialType);
        ProcessNeighbor(deps, DungeonData.Direction.EAST,      extraData.neighborE,  specialType);
        ProcessNeighbor(deps, DungeonData.Direction.SOUTHEAST, extraData.neighborSE, specialType);
        ProcessNeighbor(deps, DungeonData.Direction.SOUTH,     extraData.neighborS,  specialType);
        ProcessNeighbor(deps, DungeonData.Direction.SOUTHWEST, extraData.neighborSW, specialType);
        ProcessNeighbor(deps, DungeonData.Direction.WEST,      extraData.neighborW,  specialType);
        ProcessNeighbor(deps, DungeonData.Direction.NORTHWEST, extraData.neighborNW, specialType);
      }
    }

    DebugLog($" Finished processing {index} == {spriteName} as tile of type {specialType}", 1);
    return this;
  }

  private void ProcessNeighbor(List<IndexNeighborDependency> deps, DungeonData.Direction dir, string sprite, FPTile specialType, FPData extraData = null)
  {
    if (string.IsNullOrEmpty(sprite))
      return;
    deps.Add(new(){neighborDirection = dir, neighborIndex = this._nextDefIndex});
    AddTile(sprite, specialType, extraData, isAnimFrame: true);
  }

  private void AddTileType(tk2dSpriteDefinition def, TilesetFlagType tile, bool needsInit)
  {
    if (needsInit && (this._processedFlags & tile) == 0)
      this.InitTileType(tile);
    def.metadata.type |= tile;
    foreach (DungeonMaterial dm in this._activeMaterials)
    {
      int index = this._allMaterials.IndexOf(dm);
      if (def.metadata.dungeonRoomSubType == index || def.metadata.secondRoomSubType == index || def.metadata.thirdRoomSubType == index)
        continue; // already set up
      if (def.metadata.dungeonRoomSubType == -1)
        def.metadata.dungeonRoomSubType = index;
      else if (def.metadata.secondRoomSubType == -1)
        def.metadata.secondRoomSubType = index;
      else if (def.metadata.thirdRoomSubType == -1)
        def.metadata.thirdRoomSubType = index;
      else
        DebugWarn($"Failed to assign {def.name} to room visual subtype {index} because it's already assigned to 3 subtypes ({def.metadata.dungeonRoomSubType}, {def.metadata.secondRoomSubType}, {def.metadata.thirdRoomSubType})");
    }
  }

  private void InitTileType(TilesetFlagType tileType)
  {
    if ((this._processedFlags & tileType) > 0)
      return; // already initialized

    // NOTE: there's currently nothing to do here, but keeping this around just in case we need it later
    //       (we used to clear animations and neighbors here before doing it globally on tileset creation)

    // mark this tile type as processed
    this._processedFlags |= tileType;
  }

  private void FixTopsMatchBottoms(DungeonMaterial dm)
  {
    if (dm.facewallGrids == null || dm.facewallGrids.Length == 0)
      return;
    foreach (FacewallIndexGridDefinition figd in dm.facewallGrids)
    {
      if (!figd.topsMatchBottoms)
        continue;
      int topIndices = figd.grid.topIndices.indices.Count;
      int bottomIndices = figd.grid.bottomIndices.indices.Count;
      if (topIndices == bottomIndices)
        continue;
      DebugWarn(
        $"FacewallGrid {dm.facewallGrids.IndexOf(figd)} of DungeonMaterial {this._allMaterials.IndexOf(dm)} had topsMatchBottoms" +
        $" set with {topIndices} top walls and {bottomIndices} bottom walls. Unsetting topsMatchBottoms to prevent exceptions.");
      figd.topsMatchBottoms = false;
    }
  }

  private static TileProcessor[] InitTileProcessors()
  {
    FPTile[] tileTypes = Enum.GetValues(typeof(FPTile)) as FPTile[];
    TileProcessor[] tps = new TileProcessor[tileTypes.Length];
    // raw processor
    tps[(int)FPTile.RAW]                             = new();
    // single tile processors
    tps[(int)FPTile.FLOOR]                           = new();
    tps[(int)FPTile.WALL_TOP]                        = new();
    tps[(int)FPTile.WALL_BOTTOM]                     = new();
    tps[(int)FPTile.WALL_BOTTOM_LEFT]                = new();
    tps[(int)FPTile.WALL_BOTTOM_RIGHT]               = new();
    tps[(int)FPTile.WALL_BOTTOM_BOTH]                = new();
    tps[(int)FPTile.WALL_EDGE_TOP_LEFT]              = new();
    tps[(int)FPTile.WALL_EDGE_TOP_RIGHT]             = new();
    tps[(int)FPTile.WALL_EDGE_BOTTOM_LEFT]           = new();
    tps[(int)FPTile.WALL_EDGE_BOTTOM_RIGHT]          = new();
    tps[(int)FPTile.CEILING_CENTER]                  = new(materialProcessor: ProcessMaterialCEILING_CENTER);
    tps[(int)FPTile.CEILING_BOTTOM]                  = new(materialProcessor: ProcessMaterialCEILING_BOTTOM);
    tps[(int)FPTile.CEILING_LEFT]                    = new(materialProcessor: ProcessMaterialCEILING_LEFT);
    tps[(int)FPTile.CEILING_RIGHT]                   = new(materialProcessor: ProcessMaterialCEILING_RIGHT);
    tps[(int)FPTile.CEILING_TOP]                     = new(materialProcessor: ProcessMaterialCEILING_TOP);
    tps[(int)FPTile.CEILING_BOTTOM_LEFT]             = new(materialProcessor: ProcessMaterialCEILING_BOTTOM_LEFT);
    tps[(int)FPTile.CEILING_BOTTOM_RIGHT]            = new(materialProcessor: ProcessMaterialCEILING_BOTTOM_RIGHT);
    tps[(int)FPTile.CEILING_TOP_LEFT]                = new(materialProcessor: ProcessMaterialCEILING_TOP_LEFT);
    tps[(int)FPTile.CEILING_TOP_RIGHT]               = new(materialProcessor: ProcessMaterialCEILING_TOP_RIGHT);
    tps[(int)FPTile.CEILING_INNER_BOTTOM_LEFT]       = new(materialProcessor: ProcessMaterialCEILING_INNER_BOTTOM_LEFT);
    tps[(int)FPTile.CEILING_INNER_BOTTOM_RIGHT]      = new(materialProcessor: ProcessMaterialCEILING_INNER_BOTTOM_RIGHT);
    tps[(int)FPTile.CEILING_INNER_TOP_LEFT]          = new(materialProcessor: ProcessMaterialCEILING_INNER_TOP_LEFT);
    tps[(int)FPTile.CEILING_INNER_TOP_RIGHT]         = new(materialProcessor: ProcessMaterialCEILING_INNER_TOP_RIGHT);
    tps[(int)FPTile.CEILING_JOINT_TOP_LEFT]          = new(materialProcessor: ProcessMaterialCEILING_JOINT_TOP_LEFT);
    tps[(int)FPTile.CEILING_JOINT_TOP_RIGHT]         = new(materialProcessor: ProcessMaterialCEILING_JOINT_TOP_RIGHT);
    tps[(int)FPTile.CEILING_JOINT_BOTTOM_LEFT]       = new(materialProcessor: ProcessMaterialCEILING_JOINT_BOTTOM_LEFT);
    tps[(int)FPTile.CEILING_JOINT_BOTTOM_RIGHT]      = new(materialProcessor: ProcessMaterialCEILING_JOINT_BOTTOM_RIGHT);
    tps[(int)FPTile.CEILING_CAP_LEFT]                = new(materialProcessor: ProcessMaterialCEILING_CAP_LEFT);
    tps[(int)FPTile.CEILING_CAP_RIGHT]               = new(materialProcessor: ProcessMaterialCEILING_CAP_RIGHT);
    tps[(int)FPTile.CEILING_CAP_TOP]                 = new(materialProcessor: ProcessMaterialCEILING_CAP_TOP);
    tps[(int)FPTile.CEILING_CAP_BOTTOM]              = new(materialProcessor: ProcessMaterialCEILING_CAP_BOTTOM);
    tps[(int)FPTile.CEILING_JUNCTION]                = new(materialProcessor: ProcessMaterialCEILING_JUNCTION);
    tps[(int)FPTile.CEILING_ALL_SIDES]               = new(materialProcessor: ProcessMaterialCEILING_ALL_SIDES);
    tps[(int)FPTile.CEILING_HORIZONTAL]              = new(materialProcessor: ProcessMaterialCEILING_HORIZONTAL);
    tps[(int)FPTile.CEILING_VERTICAL]                = new(materialProcessor: ProcessMaterialCEILING_VERTICAL);
    tps[(int)FPTile.PIT_WALL_HIGH]                   = new(materialProcessor: ProcessMaterialPIT_WALL_HIGH);
    tps[(int)FPTile.PIT_WALL_LOW]                    = new(materialProcessor: ProcessMaterialPIT_WALL_LOW);
    tps[(int)FPTile.PIT_FLOOR_HIGH]                  = new(materialProcessor: ProcessMaterialPIT_FLOOR_HIGH);
    tps[(int)FPTile.PIT_FLOOR_LOW]                   = new(materialProcessor: ProcessMaterialPIT_FLOOR_LOW);
    tps[(int)FPTile.FLOOR_BORDER_RIGHT]              = new(materialProcessor: ProcessMaterialFLOOR_BORDER_RIGHT);
    tps[(int)FPTile.FLOOR_BORDER_LEFT]               = new(materialProcessor: ProcessMaterialFLOOR_BORDER_LEFT);
    tps[(int)FPTile.FLOOR_BORDER_TOP]                = new(materialProcessor: ProcessMaterialFLOOR_BORDER_TOP);
    tps[(int)FPTile.FLOOR_BORDER_BOTTOM]             = new(materialProcessor: ProcessMaterialFLOOR_BORDER_BOTTOM);
    tps[(int)FPTile.FLOOR_BORDER_TOP_RIGHT]          = new(materialProcessor: ProcessMaterialFLOOR_BORDER_TOP_RIGHT);
    tps[(int)FPTile.FLOOR_BORDER_TOP_LEFT]           = new(materialProcessor: ProcessMaterialFLOOR_BORDER_TOP_LEFT);
    tps[(int)FPTile.FLOOR_BORDER_BOTTOM_RIGHT]       = new(materialProcessor: ProcessMaterialFLOOR_BORDER_BOTTOM_RIGHT);
    tps[(int)FPTile.FLOOR_BORDER_BOTTOM_LEFT]        = new(materialProcessor: ProcessMaterialFLOOR_BORDER_BOTTOM_LEFT);
    tps[(int)FPTile.FLOOR_BORDER_INNER_TOP_RIGHT]    = new(materialProcessor: ProcessMaterialFLOOR_BORDER_INNER_TOP_RIGHT);
    tps[(int)FPTile.FLOOR_BORDER_INNER_TOP_LEFT]     = new(materialProcessor: ProcessMaterialFLOOR_BORDER_INNER_TOP_LEFT);
    tps[(int)FPTile.FLOOR_BORDER_INNER_BOTTOM_RIGHT] = new(materialProcessor: ProcessMaterialFLOOR_BORDER_INNER_BOTTOM_RIGHT);
    tps[(int)FPTile.FLOOR_BORDER_INNER_BOTTOM_LEFT]  = new(materialProcessor: ProcessMaterialFLOOR_BORDER_INNER_BOTTOM_LEFT);
    tps[(int)FPTile.PIT_BORDER_RIGHT]                = new(materialProcessor: ProcessMaterialPIT_BORDER_RIGHT);
    tps[(int)FPTile.PIT_BORDER_LEFT]                 = new(materialProcessor: ProcessMaterialPIT_BORDER_LEFT);
    tps[(int)FPTile.PIT_BORDER_TOP]                  = new(materialProcessor: ProcessMaterialPIT_BORDER_TOP);
    tps[(int)FPTile.PIT_BORDER_BOTTOM]               = new(materialProcessor: ProcessMaterialPIT_BORDER_BOTTOM);
    tps[(int)FPTile.PIT_BORDER_TOP_RIGHT]            = new(materialProcessor: ProcessMaterialPIT_BORDER_TOP_RIGHT);
    tps[(int)FPTile.PIT_BORDER_TOP_LEFT]             = new(materialProcessor: ProcessMaterialPIT_BORDER_TOP_LEFT);
    tps[(int)FPTile.PIT_BORDER_BOTTOM_RIGHT]         = new(materialProcessor: ProcessMaterialPIT_BORDER_BOTTOM_RIGHT);
    tps[(int)FPTile.PIT_BORDER_BOTTOM_LEFT]          = new(materialProcessor: ProcessMaterialPIT_BORDER_BOTTOM_LEFT);
    tps[(int)FPTile.PIT_BORDER_INNER_TOP_RIGHT]      = new(materialProcessor: ProcessMaterialPIT_BORDER_INNER_TOP_RIGHT);
    tps[(int)FPTile.PIT_BORDER_INNER_TOP_LEFT]       = new(materialProcessor: ProcessMaterialPIT_BORDER_INNER_TOP_LEFT);
    tps[(int)FPTile.PIT_BORDER_INNER_BOTTOM_RIGHT]   = new(materialProcessor: ProcessMaterialPIT_BORDER_INNER_BOTTOM_RIGHT);
    tps[(int)FPTile.PIT_BORDER_INNER_BOTTOM_LEFT]    = new(materialProcessor: ProcessMaterialPIT_BORDER_INNER_BOTTOM_LEFT);
    tps[(int)FPTile.PIT_OVERHANG_RIGHT]              = new(materialProcessor: ProcessMaterialPIT_OVERHANG_RIGHT);
    tps[(int)FPTile.PIT_OVERHANG_LEFT]               = new(materialProcessor: ProcessMaterialPIT_OVERHANG_LEFT);
    tps[(int)FPTile.PIT_OVERHANG_TOP]                = new(materialProcessor: ProcessMaterialPIT_OVERHANG_TOP);
    tps[(int)FPTile.PIT_OVERHANG_BOTTOM]             = new(materialProcessor: ProcessMaterialPIT_OVERHANG_BOTTOM);
    tps[(int)FPTile.PIT_OVERHANG_TOP_RIGHT]          = new(materialProcessor: ProcessMaterialPIT_OVERHANG_TOP_RIGHT);
    tps[(int)FPTile.PIT_OVERHANG_TOP_LEFT]           = new(materialProcessor: ProcessMaterialPIT_OVERHANG_TOP_LEFT);
    tps[(int)FPTile.PIT_OVERHANG_BOTTOM_RIGHT]       = new(materialProcessor: ProcessMaterialPIT_OVERHANG_BOTTOM_RIGHT);
    tps[(int)FPTile.PIT_OVERHANG_BOTTOM_LEFT]        = new(materialProcessor: ProcessMaterialPIT_OVERHANG_BOTTOM_LEFT);
    tps[(int)FPTile.PIT_OVERHANG_INNER_TOP_RIGHT]    = new(materialProcessor: ProcessMaterialPIT_OVERHANG_INNER_TOP_RIGHT);
    tps[(int)FPTile.PIT_OVERHANG_INNER_TOP_LEFT]     = new(materialProcessor: ProcessMaterialPIT_OVERHANG_INNER_TOP_LEFT);
    tps[(int)FPTile.PIT_OVERHANG_INNER_BOTTOM_RIGHT] = new(materialProcessor: ProcessMaterialPIT_OVERHANG_INNER_BOTTOM_RIGHT);
    tps[(int)FPTile.PIT_OVERHANG_INNER_BOTTOM_LEFT]  = new(materialProcessor: ProcessMaterialPIT_OVERHANG_INNER_BOTTOM_LEFT);
    tps[(int)FPTile.FACE_WALL_TOP]                   = new(processor: ProcessFACE_WALL_TOP);
    tps[(int)FPTile.FACE_WALL_BOTTOM]                = new(processor: ProcessFACE_WALL_BOTTOM);
    tps[(int)FPTile.CARPET_CENTER]                   = new(processor: ProcessCARPET_CENTER);
    tps[(int)FPTile.CARPET_RIGHT]                    = new(processor: ProcessCARPET_RIGHT);
    tps[(int)FPTile.CARPET_LEFT]                     = new(processor: ProcessCARPET_LEFT);
    tps[(int)FPTile.CARPET_TOP]                      = new(processor: ProcessCARPET_TOP);
    tps[(int)FPTile.CARPET_BOTTOM]                   = new(processor: ProcessCARPET_BOTTOM);
    tps[(int)FPTile.CARPET_TOP_RIGHT]                = new(processor: ProcessCARPET_TOP_RIGHT);
    tps[(int)FPTile.CARPET_TOP_LEFT]                 = new(processor: ProcessCARPET_TOP_LEFT);
    tps[(int)FPTile.CARPET_BOTTOM_RIGHT]             = new(processor: ProcessCARPET_BOTTOM_RIGHT);
    tps[(int)FPTile.CARPET_BOTTOM_LEFT]              = new(processor: ProcessCARPET_BOTTOM_LEFT);
    tps[(int)FPTile.CARPET_INNER_TOP_RIGHT]          = new(processor: ProcessCARPET_INNER_TOP_RIGHT);
    tps[(int)FPTile.CARPET_INNER_TOP_LEFT]           = new(processor: ProcessCARPET_INNER_TOP_LEFT);
    tps[(int)FPTile.CARPET_INNER_BOTTOM_RIGHT]       = new(processor: ProcessCARPET_INNER_BOTTOM_RIGHT);
    tps[(int)FPTile.CARPET_INNER_BOTTOM_LEFT]        = new(processor: ProcessCARPET_INNER_BOTTOM_LEFT);
    tps[(int)FPTile.BIG_FLOOR_CENTER]                = new(processor: ProcessBIG_FLOOR_CENTER);
    tps[(int)FPTile.BIG_FLOOR_RIGHT]                 = new(processor: ProcessBIG_FLOOR_RIGHT);
    tps[(int)FPTile.BIG_FLOOR_LEFT]                  = new(processor: ProcessBIG_FLOOR_LEFT);
    tps[(int)FPTile.BIG_FLOOR_TOP]                   = new(processor: ProcessBIG_FLOOR_TOP);
    tps[(int)FPTile.BIG_FLOOR_BOTTOM]                = new(processor: ProcessBIG_FLOOR_BOTTOM);
    tps[(int)FPTile.BIG_FLOOR_TOP_RIGHT]             = new(processor: ProcessBIG_FLOOR_TOP_RIGHT);
    tps[(int)FPTile.BIG_FLOOR_TOP_LEFT]              = new(processor: ProcessBIG_FLOOR_TOP_LEFT);
    tps[(int)FPTile.BIG_FLOOR_BOTTOM_RIGHT]          = new(processor: ProcessBIG_FLOOR_BOTTOM_RIGHT);
    tps[(int)FPTile.BIG_FLOOR_BOTTOM_LEFT]           = new(processor: ProcessBIG_FLOOR_BOTTOM_LEFT);
    // multi-tile processors
    tps[(int)FPTile.PIT_WALL_HIGH_ALL]               = new(materialProcessor: ProcessMaterialPIT_WALL_HIGH_ALL);
    return tps;
  }

  private static void ProcessMaterialCEILING_CENTER(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.centerIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_BOTTOM(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_TOP(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_INNER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_INNER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_INNER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_INNER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_JOINT_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topLeftWithNub.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_JOINT_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topRightWithNub.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_JOINT_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomLeftWithNub.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_JOINT_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomRightWithNub.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_CAP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.leftCapIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_CAP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.rightCapIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_CAP_TOP(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.topCapIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_CAP_BOTTOM(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.bottomCapIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_JUNCTION(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.quadNubs.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_ALL_SIDES(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.allSidesIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_HORIZONTAL(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.horizontalIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialCEILING_VERTICAL(int index, DungeonMaterial material, bool needsInit)
    => material.roomCeilingBorderGrid.verticalIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_WALL_HIGH(int index, DungeonMaterial material, bool needsInit)
    => material.pitLayoutGrid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_WALL_LOW(int index, DungeonMaterial material, bool needsInit)
    => material.pitLayoutGrid.topCenterIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_FLOOR_HIGH(int index, DungeonMaterial material, bool needsInit)
    => material.pitLayoutGrid.centerIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_FLOOR_LOW(int index, DungeonMaterial material, bool needsInit)
    => material.pitLayoutGrid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_TOP(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_BOTTOM(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_INNER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.topRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_INNER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.topLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_INNER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.bottomRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialFLOOR_BORDER_INNER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.roomFloorBorderGrid.bottomLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_TOP(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_BOTTOM(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_INNER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.topRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_INNER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.topLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_INNER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.bottomRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_BORDER_INNER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.pitBorderFlatGrid.bottomLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_TOP(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_BOTTOM(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_INNER_TOP_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.topRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_INNER_TOP_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.topLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_INNER_BOTTOM_RIGHT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.bottomRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessMaterialPIT_OVERHANG_INNER_BOTTOM_LEFT(int index, DungeonMaterial material, bool needsInit)
    => material.additionalPitBorderFlatGrid.bottomLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessFACE_WALL_TOP(int index, bool needsInit)
    => _ActiveFP._Facewall.grid.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessFACE_WALL_BOTTOM(int index, bool needsInit)
    => _ActiveFP._Facewall.grid.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_CENTER(int index, bool needsInit)
    => _ActiveFP._Carpet.centerIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_RIGHT(int index, bool needsInit)
    => _ActiveFP._Carpet.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_LEFT(int index, bool needsInit)
    => _ActiveFP._Carpet.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_TOP(int index, bool needsInit)
    => _ActiveFP._Carpet.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_BOTTOM(int index, bool needsInit)
    => _ActiveFP._Carpet.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_TOP_RIGHT(int index, bool needsInit)
    => _ActiveFP._Carpet.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_TOP_LEFT(int index, bool needsInit)
    => _ActiveFP._Carpet.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_BOTTOM_RIGHT(int index, bool needsInit)
    => _ActiveFP._Carpet.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_BOTTOM_LEFT(int index, bool needsInit)
    => _ActiveFP._Carpet.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_INNER_TOP_RIGHT(int index, bool needsInit)
    => _ActiveFP._Carpet.topRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_INNER_TOP_LEFT(int index, bool needsInit)
    => _ActiveFP._Carpet.topLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_INNER_BOTTOM_RIGHT(int index, bool needsInit)
    => _ActiveFP._Carpet.bottomRightNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessCARPET_INNER_BOTTOM_LEFT(int index, bool needsInit)
    => _ActiveFP._Carpet.bottomLeftNubIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_CENTER(int index, bool needsInit)
    => _ActiveFP._FloorPattern.centerIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_RIGHT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.rightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_LEFT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.leftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_TOP(int index, bool needsInit)
    => _ActiveFP._FloorPattern.topIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_BOTTOM(int index, bool needsInit)
    => _ActiveFP._FloorPattern.bottomIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_TOP_RIGHT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.topRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_TOP_LEFT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.topLeftIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_BOTTOM_RIGHT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.bottomRightIndices.AddUnique(index, clearFirst: needsInit);

  private static void ProcessBIG_FLOOR_BOTTOM_LEFT(int index, bool needsInit)
    => _ActiveFP._FloorPattern.bottomLeftIndices.AddUnique(index, clearFirst: needsInit);

  // handlers for Add___All() functions that operate on multiple tiles at once

  private static void ProcessMaterialPIT_WALL_HIGH_ALL(int index, DungeonMaterial material, bool needsInit)
  {
    material.pitLayoutGrid.topIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.topLeftIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.topRightIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.topCapIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.leftCapIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.rightCapIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.horizontalIndices.AddUnique(index, clearFirst: needsInit);
    material.pitLayoutGrid.allSidesIndices.AddUnique(index, clearFirst: needsInit);
  }
}

// internal helpers
public static partial class FloorPlannerHelpers
{
  internal static void AddUnique<T>(this List<T> list, T item)
  {
    if (!list.Contains(item))
      list.Add(item);
  }

  internal static void AddUnique(this TileIndexList til, int index, float weight = 1.0f, bool clearFirst = false)
  {
    if (til == null)
      return;
    if (clearFirst)
    {
      til.indices.Clear();
      til.indexWeights.Clear();
    }
    if (til.indices.Contains(index))
      return;
    til.indices.Add(index);
    til.indexWeights.Add(weight);
  }

  internal static TileIndexGrid CreateEmptyTileIndexGrid()
  {
    TileIndexGrid tig = ScriptableObject.CreateInstance<TileIndexGrid>();
    tig.topLeftIndices                   = new();
    tig.topIndices                       = new();
    tig.topRightIndices                  = new();
    tig.leftIndices                      = new();
    tig.centerIndices                    = new();
    tig.rightIndices                     = new();
    tig.bottomLeftIndices                = new();
    tig.bottomIndices                    = new();
    tig.bottomRightIndices               = new();
    tig.horizontalIndices                = new();
    tig.verticalIndices                  = new();
    tig.topCapIndices                    = new();
    tig.rightCapIndices                  = new();
    tig.bottomCapIndices                 = new();
    tig.leftCapIndices                   = new();
    tig.allSidesIndices                  = new();
    tig.topLeftNubIndices                = new();
    tig.topRightNubIndices               = new();
    tig.bottomLeftNubIndices             = new();
    tig.bottomRightNubIndices            = new();
    tig.topCenterLeftIndices             = new();
    tig.topCenterIndices                 = new();
    tig.topCenterRightIndices            = new();
    tig.thirdTopRowLeftIndices           = new();
    tig.thirdTopRowCenterIndices         = new();
    tig.thirdTopRowRightIndices          = new();
    tig.internalBottomLeftCenterIndices  = new();
    tig.internalBottomCenterIndices      = new();
    tig.internalBottomRightCenterIndices = new();
    tig.borderTopNubLeftIndices          = new();
    tig.borderTopNubRightIndices         = new();
    tig.borderTopNubBothIndices          = new();
    tig.borderRightNubTopIndices         = new();
    tig.borderRightNubBottomIndices      = new();
    tig.borderRightNubBothIndices        = new();
    tig.borderBottomNubLeftIndices       = new();
    tig.borderBottomNubRightIndices      = new();
    tig.borderBottomNubBothIndices       = new();
    tig.borderLeftNubTopIndices          = new();
    tig.borderLeftNubBottomIndices       = new();
    tig.borderLeftNubBothIndices         = new();
    tig.diagonalNubsTopLeftBottomRight   = new();
    tig.diagonalNubsTopRightBottomLeft   = new();
    tig.doubleNubsTop                    = new();
    tig.doubleNubsRight                  = new();
    tig.doubleNubsBottom                 = new();
    tig.doubleNubsLeft                   = new();
    tig.quadNubs                         = new();
    tig.topRightWithNub                  = new();
    tig.topLeftWithNub                   = new();
    tig.bottomRightWithNub               = new();
    tig.bottomLeftWithNub                = new();
    tig.diagonalBorderNE                 = new();
    tig.diagonalBorderSE                 = new();
    tig.diagonalBorderSW                 = new();
    tig.diagonalBorderNW                 = new();
    tig.diagonalCeilingNE                = new();
    tig.diagonalCeilingSE                = new();
    tig.diagonalCeilingSW                = new();
    tig.diagonalCeilingNW                = new();
    tig.PitInternalSquareGrids           = new();
    tig.PathPitPosts                     = new();
    tig.PathPitPostsBL                   = new();
    tig.PathPitPostsBR                   = new();
    return tig;
  }

  internal static void EnsureValid(this TileIndexGrid tig)
  {
    tig.topLeftIndices.EnsureValid();
    tig.topIndices.EnsureValid();
    tig.topRightIndices.EnsureValid();
    tig.leftIndices.EnsureValid();
    tig.centerIndices.EnsureValid();
    tig.rightIndices.EnsureValid();
    tig.bottomLeftIndices.EnsureValid();
    tig.bottomIndices.EnsureValid();
    tig.bottomRightIndices.EnsureValid();
    tig.horizontalIndices.EnsureValid();
    tig.verticalIndices.EnsureValid();
    tig.topCapIndices.EnsureValid();
    tig.rightCapIndices.EnsureValid();
    tig.bottomCapIndices.EnsureValid();
    tig.leftCapIndices.EnsureValid();
    tig.allSidesIndices.EnsureValid();
    tig.topLeftNubIndices.EnsureValid();
    tig.topRightNubIndices.EnsureValid();
    tig.bottomLeftNubIndices.EnsureValid();
    tig.bottomRightNubIndices.EnsureValid();
    tig.topCenterLeftIndices.EnsureValid();
    tig.topCenterIndices.EnsureValid();
    tig.topCenterRightIndices.EnsureValid();
    tig.thirdTopRowLeftIndices.EnsureValid();
    tig.thirdTopRowCenterIndices.EnsureValid();
    tig.thirdTopRowRightIndices.EnsureValid();
    tig.internalBottomLeftCenterIndices.EnsureValid();
    tig.internalBottomCenterIndices.EnsureValid();
    tig.internalBottomRightCenterIndices.EnsureValid();
    tig.borderTopNubLeftIndices.EnsureValid();
    tig.borderTopNubRightIndices.EnsureValid();
    tig.borderTopNubBothIndices.EnsureValid();
    tig.borderRightNubTopIndices.EnsureValid();
    tig.borderRightNubBottomIndices.EnsureValid();
    tig.borderRightNubBothIndices.EnsureValid();
    tig.borderBottomNubLeftIndices.EnsureValid();
    tig.borderBottomNubRightIndices.EnsureValid();
    tig.borderBottomNubBothIndices.EnsureValid();
    tig.borderLeftNubTopIndices.EnsureValid();
    tig.borderLeftNubBottomIndices.EnsureValid();
    tig.borderLeftNubBothIndices.EnsureValid();
    tig.diagonalNubsTopLeftBottomRight.EnsureValid();
    tig.diagonalNubsTopRightBottomLeft.EnsureValid();
    tig.doubleNubsTop.EnsureValid();
    tig.doubleNubsRight.EnsureValid();
    tig.doubleNubsBottom.EnsureValid();
    tig.doubleNubsLeft.EnsureValid();
    tig.quadNubs.EnsureValid();
    tig.topRightWithNub.EnsureValid();
    tig.topLeftWithNub.EnsureValid();
    tig.bottomRightWithNub.EnsureValid();
    tig.bottomLeftWithNub.EnsureValid();
    tig.diagonalBorderNE.EnsureValid();
    tig.diagonalBorderSE.EnsureValid();
    tig.diagonalBorderSW.EnsureValid();
    tig.diagonalBorderNW.EnsureValid();
    tig.diagonalCeilingNE.EnsureValid();
    tig.diagonalCeilingSE.EnsureValid();
    tig.diagonalCeilingSW.EnsureValid();
    tig.diagonalCeilingNW.EnsureValid();
    tig.PathPitPosts.EnsureValid();
    tig.PathPitPostsBL.EnsureValid();
    tig.PathPitPostsBR.EnsureValid();

    if (tig.PitInternalSquareGrids != null)
      foreach (TileIndexGrid pitTig in tig.PitInternalSquareGrids)
        pitTig.EnsureValid();
  }

  internal static void EnsureValid(this TileIndexList til)
  {
    if (til.indices.Count > 0)
      return;
    til.indices.Add(-1);
    til.indexWeights.Add(1.0f);
  }

  internal static IEnumerable GetIndices(this AOTileIndices aoTileIndices)
  {
    yield return aoTileIndices.AOFloorTileIndex;                       // NOTE: normal floor with no notable neighbors
    yield return aoTileIndices.AOBottomWallBaseTileIndex;              // NOTE: very bottom tile of a wall (i.e., has a floor tile south of it)
    yield return aoTileIndices.AOBottomWallTileRightIndex;             // NOTE: very bottom tile of a wall with another wall to its east
    yield return aoTileIndices.AOBottomWallTileLeftIndex;              // NOTE: very bottom tile of a wall with another wall to its west
    yield return aoTileIndices.AOBottomWallTileBothIndex;              // NOTE: very bottom tile of a wall with another wall to its west and east
    yield return aoTileIndices.AOTopFacewallRightIndex;                // unused???
    yield return aoTileIndices.AOTopFacewallLeftIndex;                 // unused???
    yield return aoTileIndices.AOTopFacewallBothIndex;                 // unused???
    yield return aoTileIndices.AOFloorWallLeft;                        // NOTE: floor with wall on west
    yield return aoTileIndices.AOFloorWallRight;                       // NOTE: floor with wall on east
    yield return aoTileIndices.AOFloorWallBoth;                        // NOTE: floor with walls on west and east
    yield return aoTileIndices.AOFloorPizzaSliceLeft;                  // NOTE: floor with wall on northwest
    yield return aoTileIndices.AOFloorPizzaSliceRight;                 // NOTE: floor with wall on northeast
    yield return aoTileIndices.AOFloorPizzaSliceBoth;                  // NOTE: floor with walls on northwest and northeast
    yield return aoTileIndices.AOFloorPizzaSliceLeftWallRight;         // NOTE: floor with walls on northwest and east
    yield return aoTileIndices.AOFloorPizzaSliceRightWallLeft;         // NOTE: floor with walls on northeast and west
    yield return aoTileIndices.AOFloorWallUpAndLeft;                   // NOTE: floor with walls on north and west
    yield return aoTileIndices.AOFloorWallUpAndRight;                  // NOTE: floor with walls on north and east
    yield return aoTileIndices.AOFloorWallUpAndBoth;                   // NOTE: floor with walls on north, west, and east
    yield return aoTileIndices.AOFloorDiagonalWallNortheast;           //
    yield return aoTileIndices.AOFloorDiagonalWallNortheastLower;      //
    yield return aoTileIndices.AOFloorDiagonalWallNortheastLowerJoint; //
    yield return aoTileIndices.AOFloorDiagonalWallNorthwest;           //
    yield return aoTileIndices.AOFloorDiagonalWallNorthwestLower;      //
    yield return aoTileIndices.AOFloorDiagonalWallNorthwestLowerJoint; //
    yield return aoTileIndices.AOBottomWallDiagonalNortheast;          //
    yield return aoTileIndices.AOBottomWallDiagonalNorthwest;          //
  }

  internal static void SetAllIndices(this AOTileIndices aoTileIndices, int index)
  {
    aoTileIndices.AOFloorTileIndex                       = index;
    aoTileIndices.AOBottomWallBaseTileIndex              = index;
    aoTileIndices.AOBottomWallTileRightIndex             = index;
    aoTileIndices.AOBottomWallTileLeftIndex              = index;
    aoTileIndices.AOBottomWallTileBothIndex              = index;
    aoTileIndices.AOTopFacewallRightIndex                = index;
    aoTileIndices.AOTopFacewallLeftIndex                 = index;
    aoTileIndices.AOTopFacewallBothIndex                 = index;
    aoTileIndices.AOFloorWallLeft                        = index;
    aoTileIndices.AOFloorWallRight                       = index;
    aoTileIndices.AOFloorWallBoth                        = index;
    aoTileIndices.AOFloorPizzaSliceLeft                  = index;
    aoTileIndices.AOFloorPizzaSliceRight                 = index;
    aoTileIndices.AOFloorPizzaSliceBoth                  = index;
    aoTileIndices.AOFloorPizzaSliceLeftWallRight         = index;
    aoTileIndices.AOFloorPizzaSliceRightWallLeft         = index;
    aoTileIndices.AOFloorWallUpAndLeft                   = index;
    aoTileIndices.AOFloorWallUpAndRight                  = index;
    aoTileIndices.AOFloorWallUpAndBoth                   = index;
    aoTileIndices.AOFloorDiagonalWallNortheast           = index;
    aoTileIndices.AOFloorDiagonalWallNortheastLower      = index;
    aoTileIndices.AOFloorDiagonalWallNortheastLowerJoint = index;
    aoTileIndices.AOFloorDiagonalWallNorthwest           = index;
    aoTileIndices.AOFloorDiagonalWallNorthwestLower      = index;
    aoTileIndices.AOFloorDiagonalWallNorthwestLowerJoint = index;
    aoTileIndices.AOBottomWallDiagonalNortheast          = index;
    aoTileIndices.AOBottomWallDiagonalNorthwest          = index;
  }

  internal static TileIndices Clone(this TileIndices original)
  {
    if (original == null)
      return null;
    return new TileIndices() {
      tilesetId                              = original.tilesetId,
      dungeonCollection                      = null, // NOTE: properly cloned later
      dungeonCollectionSupportsDiagonalWalls = original.dungeonCollectionSupportsDiagonalWalls,
      aoTileIndices                          = new AOTileIndices() {
        AOFloorTileIndex                       = original.aoTileIndices.AOFloorTileIndex,
        AOBottomWallBaseTileIndex              = original.aoTileIndices.AOBottomWallBaseTileIndex,
        AOBottomWallTileRightIndex             = original.aoTileIndices.AOBottomWallTileRightIndex,
        AOBottomWallTileLeftIndex              = original.aoTileIndices.AOBottomWallTileLeftIndex,
        AOBottomWallTileBothIndex              = original.aoTileIndices.AOBottomWallTileBothIndex,
        AOTopFacewallRightIndex                = original.aoTileIndices.AOTopFacewallRightIndex,
        AOTopFacewallLeftIndex                 = original.aoTileIndices.AOTopFacewallLeftIndex,
        AOTopFacewallBothIndex                 = original.aoTileIndices.AOTopFacewallBothIndex,
        AOFloorWallLeft                        = original.aoTileIndices.AOFloorWallLeft,
        AOFloorWallRight                       = original.aoTileIndices.AOFloorWallRight,
        AOFloorWallBoth                        = original.aoTileIndices.AOFloorWallBoth,
        AOFloorPizzaSliceLeft                  = original.aoTileIndices.AOFloorPizzaSliceLeft,
        AOFloorPizzaSliceRight                 = original.aoTileIndices.AOFloorPizzaSliceRight,
        AOFloorPizzaSliceBoth                  = original.aoTileIndices.AOFloorPizzaSliceBoth,
        AOFloorPizzaSliceLeftWallRight         = original.aoTileIndices.AOFloorPizzaSliceLeftWallRight,
        AOFloorPizzaSliceRightWallLeft         = original.aoTileIndices.AOFloorPizzaSliceRightWallLeft,
        AOFloorWallUpAndLeft                   = original.aoTileIndices.AOFloorWallUpAndLeft,
        AOFloorWallUpAndRight                  = original.aoTileIndices.AOFloorWallUpAndRight,
        AOFloorWallUpAndBoth                   = original.aoTileIndices.AOFloorWallUpAndBoth,
        AOFloorDiagonalWallNortheast           = original.aoTileIndices.AOFloorDiagonalWallNortheast,
        AOFloorDiagonalWallNortheastLower      = original.aoTileIndices.AOFloorDiagonalWallNortheastLower,
        AOFloorDiagonalWallNortheastLowerJoint = original.aoTileIndices.AOFloorDiagonalWallNortheastLowerJoint,
        AOFloorDiagonalWallNorthwest           = original.aoTileIndices.AOFloorDiagonalWallNorthwest,
        AOFloorDiagonalWallNorthwestLower      = original.aoTileIndices.AOFloorDiagonalWallNorthwestLower,
        AOFloorDiagonalWallNorthwestLowerJoint = original.aoTileIndices.AOFloorDiagonalWallNorthwestLowerJoint,
        AOBottomWallDiagonalNortheast          = original.aoTileIndices.AOBottomWallDiagonalNortheast,
        AOBottomWallDiagonalNorthwest          = original.aoTileIndices.AOBottomWallDiagonalNorthwest,
      },
      placeBorders                           = original.placeBorders,
      placePits                              = original.placePits,
      chestHighWallIndices                   = original.chestHighWallIndices?.Select(tiv => tiv?.Clone())?.ToList(),
      decalIndexGrid                         = original.decalIndexGrid.Clone(),
      patternIndexGrid                       = original.patternIndexGrid.Clone(),
      globalSecondBorderTiles                = original.globalSecondBorderTiles != null ? new List<int>(original.globalSecondBorderTiles) : null,
      edgeDecorationTiles                    = original.edgeDecorationTiles.Clone(),
    };
  }

  private static TileIndexVariant Clone(this TileIndexVariant original)
  {
    if (original == null)
      return null;
    return new TileIndexVariant() {
      index              = original.index,
      likelihood         = original.likelihood,
      overrideLayerIndex = original.overrideLayerIndex,
      overrideIndex      = original.overrideIndex,
    };
  }

  private static TileIndexGrid Clone(this TileIndexGrid original, bool create = false)
  {
    if (original == null)
      return create ? CreateEmptyTileIndexGrid() : null;
    TileIndexGrid tig = ScriptableObject.CreateInstance<TileIndexGrid>();
    tig.roomTypeRestriction               = original.roomTypeRestriction;
    tig.topLeftIndices                    = original.topLeftIndices.Clone();
    tig.topIndices                        = original.topIndices.Clone();
    tig.topRightIndices                   = original.topRightIndices.Clone();
    tig.leftIndices                       = original.leftIndices.Clone();
    tig.centerIndices                     = original.centerIndices.Clone();
    tig.rightIndices                      = original.rightIndices.Clone();
    tig.bottomLeftIndices                 = original.bottomLeftIndices.Clone();
    tig.bottomIndices                     = original.bottomIndices.Clone();
    tig.bottomRightIndices                = original.bottomRightIndices.Clone();
    tig.horizontalIndices                 = original.horizontalIndices.Clone();
    tig.verticalIndices                   = original.verticalIndices.Clone();
    tig.topCapIndices                     = original.topCapIndices.Clone();
    tig.rightCapIndices                   = original.rightCapIndices.Clone();
    tig.bottomCapIndices                  = original.bottomCapIndices.Clone();
    tig.leftCapIndices                    = original.leftCapIndices.Clone();
    tig.allSidesIndices                   = original.allSidesIndices.Clone();
    tig.topLeftNubIndices                 = original.topLeftNubIndices.Clone();
    tig.topRightNubIndices                = original.topRightNubIndices.Clone();
    tig.bottomLeftNubIndices              = original.bottomLeftNubIndices.Clone();
    tig.bottomRightNubIndices             = original.bottomRightNubIndices.Clone();
    tig.extendedSet                       = original.extendedSet;
    tig.topCenterLeftIndices              = original.topCenterLeftIndices.Clone();
    tig.topCenterIndices                  = original.topCenterIndices.Clone();
    tig.topCenterRightIndices             = original.topCenterRightIndices.Clone();
    tig.thirdTopRowLeftIndices            = original.thirdTopRowLeftIndices.Clone();
    tig.thirdTopRowCenterIndices          = original.thirdTopRowCenterIndices.Clone();
    tig.thirdTopRowRightIndices           = original.thirdTopRowRightIndices.Clone();
    tig.internalBottomLeftCenterIndices   = original.internalBottomLeftCenterIndices.Clone();
    tig.internalBottomCenterIndices       = original.internalBottomCenterIndices.Clone();
    tig.internalBottomRightCenterIndices  = original.internalBottomRightCenterIndices.Clone();
    tig.borderTopNubLeftIndices           = original.borderTopNubLeftIndices.Clone();
    tig.borderTopNubRightIndices          = original.borderTopNubRightIndices.Clone();
    tig.borderTopNubBothIndices           = original.borderTopNubBothIndices.Clone();
    tig.borderRightNubTopIndices          = original.borderRightNubTopIndices.Clone();
    tig.borderRightNubBottomIndices       = original.borderRightNubBottomIndices.Clone();
    tig.borderRightNubBothIndices         = original.borderRightNubBothIndices.Clone();
    tig.borderBottomNubLeftIndices        = original.borderBottomNubLeftIndices.Clone();
    tig.borderBottomNubRightIndices       = original.borderBottomNubRightIndices.Clone();
    tig.borderBottomNubBothIndices        = original.borderBottomNubBothIndices.Clone();
    tig.borderLeftNubTopIndices           = original.borderLeftNubTopIndices.Clone();
    tig.borderLeftNubBottomIndices        = original.borderLeftNubBottomIndices.Clone();
    tig.borderLeftNubBothIndices          = original.borderLeftNubBothIndices.Clone();
    tig.diagonalNubsTopLeftBottomRight    = original.diagonalNubsTopLeftBottomRight.Clone();
    tig.diagonalNubsTopRightBottomLeft    = original.diagonalNubsTopRightBottomLeft.Clone();
    tig.doubleNubsTop                     = original.doubleNubsTop.Clone();
    tig.doubleNubsRight                   = original.doubleNubsRight.Clone();
    tig.doubleNubsBottom                  = original.doubleNubsBottom.Clone();
    tig.doubleNubsLeft                    = original.doubleNubsLeft.Clone();
    tig.quadNubs                          = original.quadNubs.Clone();
    tig.topRightWithNub                   = original.topRightWithNub.Clone();
    tig.topLeftWithNub                    = original.topLeftWithNub.Clone();
    tig.bottomRightWithNub                = original.bottomRightWithNub.Clone();
    tig.bottomLeftWithNub                 = original.bottomLeftWithNub.Clone();
    tig.diagonalBorderNE                  = original.diagonalBorderNE.Clone();
    tig.diagonalBorderSE                  = original.diagonalBorderSE.Clone();
    tig.diagonalBorderSW                  = original.diagonalBorderSW.Clone();
    tig.diagonalBorderNW                  = original.diagonalBorderNW.Clone();
    tig.diagonalCeilingNE                 = original.diagonalCeilingNE.Clone();
    tig.diagonalCeilingSE                 = original.diagonalCeilingSE.Clone();
    tig.diagonalCeilingSW                 = original.diagonalCeilingSW.Clone();
    tig.diagonalCeilingNW                 = original.diagonalCeilingNW.Clone();
    tig.CenterCheckerboard                = original.CenterCheckerboard;
    tig.CheckerboardDimension             = original.CheckerboardDimension;
    tig.CenterIndicesAreStrata            = original.CenterIndicesAreStrata;
    tig.PitInternalSquareGrids            = original.PitInternalSquareGrids?.Select(tig => tig?.Clone())?.ToList();
    tig.PitInternalSquareOptions          = original.PitInternalSquareOptions == null ? null : new PitSquarePlacementOptions() {
      PitSquareChance  = original.PitInternalSquareOptions.PitSquareChance,
      CanBeFlushLeft   = original.PitInternalSquareOptions.CanBeFlushLeft,
      CanBeFlushRight  = original.PitInternalSquareOptions.CanBeFlushRight,
      CanBeFlushBottom = original.PitInternalSquareOptions.CanBeFlushBottom,
    };
    tig.PitBorderIsInternal               = original.PitBorderIsInternal;
    tig.PitBorderOverridesFloorTile       = original.PitBorderOverridesFloorTile;
    tig.CeilingBorderUsesDistancedCenters = original.CeilingBorderUsesDistancedCenters;
    tig.UsesRatChunkBorders               = original.UsesRatChunkBorders;
    tig.RatChunkNormalSet                 = original.RatChunkNormalSet.Clone();
    tig.RatChunkBottomSet                 = original.RatChunkBottomSet.Clone();
    tig.PathFacewallStamp                 = original.PathFacewallStamp;
    tig.PathSidewallStamp                 = original.PathSidewallStamp;
    tig.PathPitPosts                      = original.PathPitPosts.Clone();
    tig.PathPitPostsBL                    = original.PathPitPostsBL.Clone();
    tig.PathPitPostsBR                    = original.PathPitPostsBR.Clone();
    tig.PathStubNorth                     = original.PathStubNorth;
    tig.PathStubEast                      = original.PathStubEast;
    tig.PathStubSouth                     = original.PathStubSouth;
    tig.PathStubWest                      = original.PathStubWest;
    return tig;
  }

  private static TileIndexList Clone(this TileIndexList original)
  {
    if (original == null)
      return null;
    return new TileIndexList() {
      indices      = new List<int>(original.indices),
      indexWeights = new List<float>(original.indexWeights),
    };
  }

  internal static DungeonMaterial Clone(this DungeonMaterial original)
  {
    if (original == null)
      return null;
    DungeonMaterial dm = ScriptableObject.CreateInstance<DungeonMaterial>();
    dm.wallShards                        = original.wallShards.Clone();
    dm.bigWallShards                     = original.bigWallShards.Clone();
    dm.bigWallShardDamageThreshold       = original.bigWallShardDamageThreshold;
    dm.fallbackVerticalTileMapEffects    = original.fallbackVerticalTileMapEffects != null
      ? (VFXComplex[])original.fallbackVerticalTileMapEffects.Clone()
      : null;
    dm.fallbackHorizontalTileMapEffects  = original.fallbackHorizontalTileMapEffects != null
      ? (VFXComplex[])original.fallbackHorizontalTileMapEffects.Clone()
      : null;
    dm.pitfallVFXPrefab                  = original.pitfallVFXPrefab;
    dm.UsePitAmbientVFX                  = original.UsePitAmbientVFX;
    dm.AmbientPitVFX                     = original.AmbientPitVFX != null ? new List<GameObject>(original.AmbientPitVFX) : null;
    dm.PitVFXMinCooldown                 = original.PitVFXMinCooldown;
    dm.PitVFXMaxCooldown                 = original.PitVFXMaxCooldown;
    dm.ChanceToSpawnPitVFXOnCooldown     = original.ChanceToSpawnPitVFXOnCooldown;
    dm.UseChannelAmbientVFX              = original.UseChannelAmbientVFX;
    dm.ChannelVFXMinCooldown             = original.ChannelVFXMinCooldown;
    dm.ChannelVFXMaxCooldown             = original.ChannelVFXMaxCooldown;
    dm.AmbientChannelVFX                 = original.AmbientChannelVFX != null ? new List<GameObject>(original.AmbientChannelVFX) : null;
    dm.stampFailChance                   = original.stampFailChance;
    dm.overrideTableTable                = original.overrideTableTable == null ? null : new GenericLootTable(){
      defaultItemDrops   = original.overrideTableTable.defaultItemDrops.Clone(),
      includedLootTables = new List<GenericLootTable>(original.overrideTableTable.includedLootTables),
      tablePrerequisites = original.overrideTableTable.tablePrerequisites.Clone() as DungeonPrerequisite[],
    };
    dm.supportsPits                      = original.supportsPits;
    dm.doPitAO                           = original.doPitAO;
    dm.pitsAreOneDeep                    = original.pitsAreOneDeep;
    dm.supportsDiagonalWalls             = original.supportsDiagonalWalls;
    dm.supportsUpholstery                = original.supportsUpholstery;
    dm.carpetIsMainFloor                 = original.carpetIsMainFloor;
    dm.carpetGrids                       = original.carpetGrids != null
      ? original.carpetGrids.Select(tig => tig.Clone()).ToArray()
      : null;
    dm.supportsChannels                  = original.supportsChannels;
    dm.minChannelPools                   = original.minChannelPools;
    dm.maxChannelPools                   = original.maxChannelPools;
    dm.channelTenacity                   = original.channelTenacity;
    dm.channelGrids                      = original.channelGrids != null
      ? original.channelGrids.Select(tig => tig.Clone()).ToArray()
      : null;
    dm.supportsLavaOrLavalikeSquares     = original.supportsLavaOrLavalikeSquares;
    dm.lavaGrids                         = original.lavaGrids != null
      ? original.lavaGrids.Select(tig => tig.Clone()).ToArray()
      : null;
    dm.supportsIceSquares                = original.supportsIceSquares;
    dm.iceGrids                          = original.iceGrids != null
      ? original.iceGrids.Select(tig => tig.Clone()).ToArray()
      : null;
    dm.roomFloorBorderGrid               = original.roomFloorBorderGrid.Clone(create: true);
    dm.roomCeilingBorderGrid             = original.roomCeilingBorderGrid.Clone(create: true);
    dm.pitLayoutGrid                     = original.pitLayoutGrid.Clone(create: true);
    dm.pitBorderFlatGrid                 = original.pitBorderFlatGrid.Clone(create: true);
    dm.pitBorderRaisedGrid               = original.pitBorderRaisedGrid.Clone(create: true);
    dm.additionalPitBorderFlatGrid       = original.additionalPitBorderFlatGrid.Clone(create: true);
    dm.outerCeilingBorderGrid            = original.outerCeilingBorderGrid.Clone(create: true);
    dm.floorSquareDensity                = original.floorSquareDensity;
    dm.floorSquares                      = original.floorSquares != null
      ? original.floorSquares.Select(tig => tig.Clone()).ToArray()
      : null;
    dm.usesFacewallGrids                 = original.usesFacewallGrids;
    dm.facewallGrids                     = original.facewallGrids != null
      ? original.facewallGrids.Select(figd => figd.Clone()).ToArray()
      : null;
    dm.usesInternalMaterialTransitions   = original.usesInternalMaterialTransitions;
    dm.usesProceduralMaterialTransitions = original.usesProceduralMaterialTransitions;
    dm.internalMaterialTransitions       = original.internalMaterialTransitions != null
      ? original.internalMaterialTransitions.Select(rimt => rimt.Clone()).ToArray()
      : null;
    dm.secretRoomWallShardCollections    = original.secretRoomWallShardCollections != null ? new List<GameObject>(original.secretRoomWallShardCollections) : null;
    dm.overrideStoneFloorType            = original.overrideStoneFloorType;
    dm.overrideFloorType                 = original.overrideFloorType;
    dm.useLighting                       = original.useLighting;
    dm.lightPrefabs                      = original.lightPrefabs.Clone();
    dm.facewallLightStamps               = original.facewallLightStamps != null ? new List<LightStampData>(original.facewallLightStamps) : null;;
    dm.sidewallLightStamps               = original.sidewallLightStamps != null ? new List<LightStampData>(original.sidewallLightStamps) : null;;
    dm.usesDecalLayer                    = original.usesDecalLayer;
    dm.decalIndexGrid                    = original.decalIndexGrid.Clone(create: true);
    dm.decalLayerStyle                   = original.decalLayerStyle;
    dm.decalSize                         = original.decalSize;
    dm.decalSpacing                      = original.decalSpacing;
    dm.usesPatternLayer                  = original.usesPatternLayer;
    dm.patternIndexGrid                  = original.patternIndexGrid.Clone(create: true);
    dm.patternLayerStyle                 = original.patternLayerStyle;
    dm.patternSize                       = original.patternSize;
    dm.patternSpacing                    = original.patternSpacing;
    dm.forceEdgesDiagonal                = original.forceEdgesDiagonal;
    dm.exteriorFacadeBorderGrid          = original.exteriorFacadeBorderGrid.Clone(create: true);
    dm.facadeTopGrid                     = original.facadeTopGrid.Clone(create: true);
    dm.bridgeGrid                        = original.bridgeGrid.Clone(create: true);
    return dm;
  }

  private static WeightedGameObjectCollection Clone(this WeightedGameObjectCollection original)
  {
    if (original == null)
      return null;
    return new WeightedGameObjectCollection() {
      elements = original.elements != null ? new List<WeightedGameObject>(original.elements) : null
    };
  }

  private static FacewallIndexGridDefinition Clone(this FacewallIndexGridDefinition original)
  {
    if (original == null)
      return null;
    return new FacewallIndexGridDefinition() {
      grid                      = original.grid != null ? original.grid.Clone() : null,
      minWidth                  = original.minWidth,
      maxWidth                  = original.maxWidth,
      hasIntermediaries         = original.hasIntermediaries,
      minIntermediaryBuffer     = original.minIntermediaryBuffer,
      maxIntermediaryBuffer     = original.maxIntermediaryBuffer,
      minIntermediaryLength     = original.minIntermediaryLength,
      maxIntermediaryLength     = original.maxIntermediaryLength,
      topsMatchBottoms          = original.topsMatchBottoms,
      middleSectionSequential   = original.middleSectionSequential,
      canExistInCorners         = original.canExistInCorners,
      forceEdgesInCorners       = original.forceEdgesInCorners,
      canAcceptWallDecoration   = original.canAcceptWallDecoration,
      canAcceptFloorDecoration  = original.canAcceptFloorDecoration,
      forcedStampMatchingStyle  = original.forcedStampMatchingStyle,
      canBePlacedInExits        = original.canBePlacedInExits,
      chanceToPlaceIfPossible   = original.chanceToPlaceIfPossible,
      perTileFailureRate        = original.perTileFailureRate,
    };
  }

  private static RoomInternalMaterialTransition Clone(this RoomInternalMaterialTransition original)
  {
    if (original == null)
      return null;
    return new RoomInternalMaterialTransition() {
      transitionGrid = original.transitionGrid.Clone(),
      materialTransition = original.materialTransition,
      proceduralThreshold = original.proceduralThreshold,
    };
  }
}
