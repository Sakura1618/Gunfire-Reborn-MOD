using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// F3 — ESP overlay.
///
/// Entities: enemies from <c>NewPlayerManager.GetMonsters()</c>; everything else from
/// <c>NewPlayerManager.PlayerDict</c>, classified with <c>GRAssist.EspTables.Classify(int)</c>
/// (owned by the refmining workstream — not edited here).
/// Main thread: <c>CameraManager.MainCameraCom.WorldToScreenPoint</c> -> <see cref="EspItem"/> primitives published under a
/// lock (<see cref="CollectImGui"/>); the render thread draws them on the ImGui foreground draw list
/// (ImGuiUi.DrawEsp). Every game lookup is null-checked, the walk is inside a try/catch, and a per-frame cap
/// bounds the work.
/// </summary>
internal sealed class EspFeature
{
    private readonly HashSet<int> _seen = new();   // v0.5.0: entity ids already drawn this frame
    private int _dedup;
    private int _drawnLast;
    private bool _collectLogged;
    private readonly Dictionary<EspCategory, int> _catCounts = new();
    private readonly Dictionary<long, string> _nameCache = new();
    // v0.4.3+ diagnostics: how every entity the game exposes is CLASSIFIED (independent of the
    // category toggles), so the log proves the mapping - e.g. that the ubiquitous jars
    // (FightType 268435713) now classify as Other rather than Portal. See docs/history/verification.md.
    // v0.33.0 (perf): value-tuple keys - Note() runs for EVERY entity EVERY frame and used to allocate one or two
    // interpolated strings per entity just to count them; the strings are now built only for the 10 s ESP_TYPES line.
    private readonly Dictionary<(int Ft, EspCategory Cat), int> _ftCounts = new();
    private readonly Dictionary<(int Ft, int Shape, int Sid), int> _portalKeys = new();
    private readonly Dictionary<int, int> _vaultShapes = new();   // v0.14.0 (A): shape -> count for vault entities
    private float _lastTypeCensus;
    private float _npcProbeNext;   // v0.22.0: ESP_NPC shop probe (one line / 2 s, log only)

    // ---- v0.23.0: hide an NPC after its first interaction (InteractStatus == 2) ----------------------
    // Sticky per ObjectID for the rest of the level (cleared on a Plugin.LevelEpoch change), bounded, and
    // fail-open on every read error. Only EspCategory.Npc entities go through this path - chests/portals keep
    // using SkipOpenedChest. Evidence: docs/evidence/npc-ui-evidence.md 3.
    private readonly HashSet<int> _npcDone = new();
    private int _npcDoneEpoch = -1;
    private int _npcDoneLines;                  // ESP_NPC_DONE session cap (~200 lines)
    private float _npcDoneNext;                 // ESP_NPC_DONE 5 s throttle
    private const int NpcDoneMax = 256;

    // ---- v0.23.0: per-group drop counts for the ESP_DRAWN dropGroups=[...] field ---------------------
    private readonly Dictionary<DropKind, int> _dropCounts = new();

    // ---- v0.25.0: 掉落物名称 (ESP/DropItemNames) -------------------------------------------------------
    // Every ground drop used to draw the FAMILY label (EspTables.DefaultLabel(Drop) = 掉落), because the
    // entity's own SID is the drop shape/type id, so ItemData.GetWeaponData/GetItemData missed and every pile
    // fell through to the family text. The real item SID comes from the drop component / the carried item:
    //   OCDropBase.DropFirstItemSID   property, getter RVA 0xFEB0D0        - api-27663057:2442 / 1161155
    //   OCDropBase.WeaponInfo         public ItemObject field             - api-27663057:2398
    //   ItemObject.SID / .ItemID      public fields                       - api-27663057:1673 / 941892
    //   NewPlayerObject.CurItemID     public field                        - api-27663057:2063
    //   ItemManager.GetItemByID(int)  static                              - api-27663057:1644
    // then DataHelper.ItemData.instance.GetWeaponData/GetItemData/GetRareItemData/GetKeyItemDataByShape
    // (api-27663057:919 / 1475010 / 1475046 / 1475043) -> itemdataclass.Name (api-27663057:954), with
    // DataHelper.RelicData.instance.GetRelicData(sid).Name (api-27663057:933 / relicdataclass.Name 1478889)
    // as the last try. Two caches keep reflection off the frame path: per ObjectID (the item never changes
    // under one drop) and per item SID (one dataclass lookup per distinct item for the whole session).
    private sealed class DropIdent
    {
        public int Sid, Shape, ItemSid;
        public string Name;
    }
    private readonly Dictionary<int, DropIdent> _dropIdent = new();
    private readonly Dictionary<int, string> _dropNameById = new();   // itemSid -> name ("" = proven miss)
    private int _dropNameEpoch = -1;      // Plugin.LevelEpoch the id map belongs to
    // v0.25.0 r2: the dataclass singletons, resolved ONCE through reflection that actually works on an
    // inherited static (see ResolveSingleton). A failure is retried at most every 5 s (tables load lazily).
    private object _itemTable, _relicTable;
    private string _tableHow = "none";    // prop | field | gameapi | no-type | no-method
    private float _tableNext;
    private string _nameApiState;         // last ESP_NAME_API detail (dedup: one line per state change)
    private int _nameApiLines;            // ESP_NAME_API session cap
    private const int NameApiMax = 12;
    private int _dropNameMissLines;       // ESP_NAME_MISS session cap (<= 20 lines)
    private float _dropNameMissNext;      // ESP_NAME_MISS 5 s throttle
    private const int DropIdentMax = 512;
    private const int DropNameMax = 512;
    private const int DropLabelChars = 18;    // ~18 characters, longer names are elided
    private const int ShapeNameKey = 0x40000000;   // shape-keyed cache rows (no item SID available)

    // ---- v0.30.0: 标签前缀 / 宝箱误判 / 逐实体缓存 / 每帧耗时 ------------------------------------------
    // `#NT#` (and any `#XX#` marker) is a localization tag the game's own UI strips before showing text.
    // It is stripped at RENDER time only - the dataclass string stays untouched, so cache keys do not change.
    private static readonly Regex TagPrefix = new(@"^#[A-Za-z0-9_]+#", RegexOptions.Compiled);
    private const int TagStripPasses = 4;          // "#NT#""#S1#"... - a handful of leading tags at most

    // One cache entry per entity. The classification, the chest-component verdict and the interact state are
    // ALL reflection-backed, so each is computed once per entity (keyed by ObjectID, invalidated when
    // sid/shape change, cleared on a level change) instead of every frame.
    private sealed class EntCache
    {
        public int Sid, Shape, Ft;
        public bool ChestCom;        // NPCOPCom is one of the *Box NPCs (OCItemBoxNpc & co)
        public ChestState St;        // the ReadChest result (InteractStatus/Type/IsAniOpen/Opened)
        public bool Probed;          // ChestCom / St filled
    }
    private readonly Dictionary<int, EntCache> _ent = new();
    private int _entEpoch = -1;
    private const int EntCacheMax = 1024;
    private int _namedThisFrame;                  // ESP_COST named=<labels resolved this frame>
    private float _costNext;                      // ESP_COST 1 s throttle
    private int _mismatchLines;                   // ESP_DROP_MISMATCH session cap (<= 20)
    private float _mismatchNext;                  // ESP_DROP_MISMATCH 5 s throttle
    private int _fixCatLines;                     // ESP_FIXCAT session cap (<= 10)

    // ---- v0.18.0: 过滤开过的宝箱 (opened-chest filter) ------------------------------------------
    private int _chestOpen;                     // ESP_TYPES chestOpen=<n> (skip events in this census window)
    private bool _chestFilterSet, _chestFilterOn;   // the ESP_CHEST filter=on|off change detector


    // ---- v0.18.0: the sticky 金库 memory (a shot-open vault keeps its box) ------------------------------
    // Every entity that classifies Vault is remembered as ObjectID -> (world position, height, sid, shape,
    // ft). While the id exists it is classified Vault REGARDLESS of its current (FightType, Shape) - the shot
    // may re-classify or hide the door (vault-shapes-evidence.md 4.2). When the id disappears from PlayerDict
    // a marker is kept at the remembered position for the rest of the LEVEL and drawn through the same
    // EspItem pipeline. The whole cache is cleared on a Plugin.LevelEpoch change and capped at 32 entries.
    private sealed class VaultMark
    {
        public Vector3 Pos;
        public float Height;
        public int Sid, Shape, Ft;
        public float LastSeen;
        public bool Gone;
    }
    private readonly Dictionary<int, VaultMark> _vaultMarks = new();
    private readonly HashSet<int> _vaultSeen = new();      // mark ids visited by this frame's walk
    private int _vaultEpoch = -1;
    private const int VaultMarkMax = 32;

    public int DrawnLast => _drawnLast;

    // ---- v0.7.0 ImGui path -------------------------------------------------------------------

    internal const int MaxItems = 400;

    /// <summary>One ESP primitive, produced on the main thread and drawn by the render thread.</summary>
    internal struct EspItem
    {
        public float X0, Y0, X1, Y1;
        public float LineFromX, LineFromY;
        public uint Col;             // IM_COL32
        public string Label;
        public bool Box, Line, LabelOn;
    }

    private static readonly EspItem[] _shared = new EspItem[MaxItems];
    private static int _sharedCount;
    private static readonly object _sharedLock = new();
    private readonly List<EspItem> _build = new(MaxItems);

    /// <summary>Render thread: take this frame's primitives (copied under the lock, no allocation).</summary>
    internal static int CopyForImGui(EspItem[] dst)
    {
        lock (_sharedLock)
        {
            int n = Math.Min(_sharedCount, dst.Length);
            if (n > 0) Array.Copy(_shared, dst, n);
            return n;
        }
    }

    // ---- v0.10.0 enemy skeleton (feasibility 2) ----------------------------------------------

    /// <summary>One bone segment in backbuffer pixels (main thread -> render thread, same as EspItem).</summary>
    internal struct BoneSeg
    {
        public float X0, Y0, X1, Y1;
        public uint Col;
    }

    // Its own budget: the ESP's 400 items would fit ~3 monsters, bones need far more.
    internal const int MaxBoneSegs = 2048;
    private static readonly BoneSeg[] _boneShared = new BoneSeg[MaxBoneSegs];
    private static int _boneCount;
    private readonly List<BoneSeg> _boneBuild = new(MaxBoneSegs);
    private readonly HashSet<int> _boneSeen = new();

    /// <summary>Render thread: take this frame's bone segments (copied under the lock, no allocation).</summary>
    internal static int CopyBonesForImGui(BoneSeg[] dst)
    {
        lock (_sharedLock)
        {
            int n = Math.Min(_boneCount, dst.Length);
            if (n > 0) Array.Copy(_boneShared, dst, n);
            return n;
        }
    }

    /// <summary>
    /// v0.10.0: the per-enemy bone cache. SkinnedMeshRenderer.bones materialises a NEW Transform[] per call in
    /// IL2CPP interop and Transform.position is a call per bone, so the array, the parent indices and the depth
    /// filter are read ONCE per model and re-validated at most every ~2 s against a cheap identity (the
    /// renderer's GetInstanceID). The per-frame path then only reads positions and projects - no allocation.
    /// </summary>
    private sealed class BoneCache
    {
        public int Id;             // renderer instance id (identity)
        public IntPtr RootPtr;     // v0.20.2: native pointer of the entity root the bones were read from
        public Transform[] Bones;
        public int[] Parent;       // index into Bones, -1 = the parent is not part of the mesh's bone set
        public byte[] Depth;       // chain depth, for the OnlyMajorBones filter
        public bool[] Skip;        // v0.13.3: prop/cloth/weapon/ik/helper bone - never drawn, never bridged
        public bool[] Keep;        // v0.13.3: keep-list (head) - exempt from the depth filter
        public int Dropped;        // v0.13.3: how many bones Skip excludes (for the SKELETON bones= count)
        public int NonBiped;       // v0.15.0: how many of Dropped were the non-Biped extras of a Biped rig
        public bool Biped;         // v0.15.0: the mesh carries a Bip001 rig -> only the Biped chain is the figure
        public int Orphans;        // v0.13.3: bones whose parent is not in the mesh's bone set (never bridged)
        public float NextValidate;
        public float Extent;       // v0.13.1: world-space diagonal of the bone positions (degenerate check)
        public string Name = "";   // v0.13.1: the chosen renderer's name (diagnostics)
    }

    private static readonly Dictionary<int, BoneCache> _boneCache = new();
    private static int _boneEpoch = -1;   // v0.20.2: Plugin.LevelEpoch the cache belongs to
    private static int _boneRebuilds, _boneCacheHits, _boneSegsDrawn, _boneEnemies, _boneTotal;
    private static bool _skeletonOn, _skeletonRevertLogged;
    private static float _boneSx = 1f, _boneSy = 1f;
    private static readonly List<int> _boneDrop = new(16);
    private static readonly System.Diagnostics.Stopwatch _boneWatch = new();

    // ---- v0.13.3 bone filter -------------------------------------------------------------------
    // The "spider-leg" fan at the hip is a cluster of PROP bones (cloth/weapon/tail/ik/helper) - they all
    // hang off the pelvis, so every one of them draws a segment from the hip outward. They are excluded from
    // the figure by name; the head is on the keep-list so the depth filter (OnlyMajorBones) can never drop it.
    private static readonly string[] BoneDropNames =
        { "weapon", "gun", "prop", "cloth", "tail", "ik", "helper", "dummy", "trail", "effect" };
    private static readonly string[] BoneKeepNames = { "head" };
    /// <summary>v0.13.3: the picked renderer's bones are named ONCE per mesh (identity key), not every rebuild.</summary>
    private static readonly HashSet<string> _boneNamed = new();

    private static bool NameMatches(string name, string[] needles)
    {
        if (string.IsNullOrEmpty(name)) return false;
        for (int i = 0; i < needles.Length; i++)
            if (name.IndexOf(needles[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    private static bool IsPropBone(string name) => NameMatches(name, BoneDropNames);
    private static bool IsKeepBone(string name) => NameMatches(name, BoneKeepNames);

    internal static bool SkeletonOn => _skeletonOn;

    /// <summary>
    /// Main thread: project every cached enemy's bones and publish parent->child segments for the ESP draw list.
    /// Drawing only - no game state is touched, so "revert" just drops the cache and stops publishing.
    /// </summary>
    public void CollectSkeleton()
    {
        try
        {
            if (!Settings.Enabled.Value || !Settings.SkeletonEnable.Value || !Plugin.InLevel || Extra.HeroDead)
            {
                RevertSkeleton(!Settings.SkeletonEnable.Value ? "off"
                    : !Plugin.InLevel ? "not-in-level"
                    : Extra.HeroDead ? "dead" : "master-off");
                return;
            }
            var cam = CameraManager.MainCameraCom;
            if (cam == null) return;
            _skeletonOn = true;
            _skeletonRevertLogged = false;

            _boneWatch.Restart();
            if (_boneEpoch != Plugin.LevelEpoch)
            {
                _boneEpoch = Plugin.LevelEpoch;
                _boneCache.Clear();   // v0.20.2: cached Transform[] never survives a scene change
            }
            _boneBuild.Clear();
            _boneSeen.Clear();
            _boneSegsDrawn = 0;
            _boneEnemies = 0;
            _boneTotal = 0;
            _boneSx = ImGuiBackend.BbWidth > 0 ? ImGuiBackend.BbWidth / (float)Screen.width : 1f;
            _boneSy = ImGuiBackend.BbHeight > 0 ? ImGuiBackend.BbHeight / (float)Screen.height : 1f;

            float range = Mathf.Clamp(Settings.SkeletonRange.Value, 5f, 300f);
            bool visibleOnly = Settings.SkeletonVisibleOnly.Value;
            bool majorOnly = Settings.SkeletonMajorOnly.Value;
            int maxEnemies = Mathf.Clamp(Settings.SkeletonMaxEnemies.Value, 1, 16);
            uint col = Col32(Settings.Hex(Settings.ColSkeleton, new Color(0f, 0.9f, 1f)));
            float now = Time.realtimeSinceStartup;
            Vector3 camPos = cam.transform.position;

            var monsters = NewPlayerManager.GetMonsters();
            if (monsters != null)
                for (int i = 0; i < monsters.Count && _boneEnemies < maxEnemies; i++)
                    SkeletonOne(monsters[i], cam, camPos, range, visibleOnly, majorOnly, col, now);

            var dict = NewPlayerManager.PlayerDict;
            if (dict != null)
                foreach (var kv in dict)
                {
                    if (_boneEnemies >= maxEnemies) break;
                    SkeletonOne(kv.Value, cam, camPos, range, visibleOnly, majorOnly, col, now);
                }

            PublishBones();

            // drop the cache for enemies that are no longer drawn (left range / off screen / died / despawned)
            if (_boneCache.Count > 0)
            {
                _boneDrop.Clear();
                foreach (var kv in _boneCache) if (!_boneSeen.Contains(kv.Key)) _boneDrop.Add(kv.Key);
                foreach (var id in _boneDrop) _boneCache.Remove(id);
            }

            _boneWatch.Stop();
            Plugin.HeartbeatThrottled("SKELETON",
                "enemies=" + _boneEnemies + " bones=" + _boneTotal + " drawn=" + _boneSegsDrawn +
                " ms=" + _boneWatch.Elapsed.TotalMilliseconds.ToString("F2") +
                " cacheHits=" + _boneCacheHits + " rebuilds=" + _boneRebuilds +
                " range=" + range.ToString("F0") + "m visibleOnly=" + (visibleOnly ? "1" : "0") +
                " majorOnly=" + (majorOnly ? "1" : "0"), 5.0);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("SKELETON_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    private void SkeletonOne(NewPlayerObject o, Camera cam, Vector3 camPos, float range, bool visibleOnly,
        bool majorOnly, uint col, float now)
    {
        if (o == null) return;
        try { if (Cat(o) != EspCategory.Enemy) return; } catch { return; }
        int id = 0;
        try { id = o.ObjectID; } catch { }
        if (id == 0) return;
        // v0.13.3: use the SAME anchor the ESP boxes use (centerPointTrans, else gameTrans). o.gameTrans.position
        // turned out to report ~10 km for some monsters (SKELETON_SKIP reason=range dist=10003.0m), which made
        // the range/visibility gates reject them (enemies=0) while their BONE positions were perfectly sane.
        Vector3 pos;
        try
        {
            var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
            if (anchor == null) { SkeletonSkip("no-anchor", id, -1f, -1); return; }
            pos = anchor.position;
        }
        catch { SkeletonSkip("no-anchor", id, -1f, -1); return; }
        float dist = Vector3.Distance(camPos, pos);
        // v0.13.1: every skip is logged (throttled), so "enemies=0" can never be silent again - the v0.13.0
        // report showed enemies=0 while the outline tracked 12 in the same second.
        if (dist > range) { SkeletonSkip("range", id, dist, -1); return; }
        if (visibleOnly && !OnScreen(cam, pos)) { SkeletonSkip("invisible", id, dist, -1); return; }

        var cache = GetBoneCache(id, o, now);
        if (cache == null) { SkeletonSkip("no-renderer", id, dist, -1); return; }
        if (cache.Bones.Length < 5 || cache.Extent < 0.4f)
        {
            SkeletonSkip("degenerate", id, dist, cache.Bones.Length);
            if (Plugin.ShouldLog("SKELETON_SKIP", 5.0))
                Plugin.Heartbeat("SKELETON_SKIP", "reason=degenerate bones=" + cache.Bones.Length +
                " extent=" + cache.Extent.ToString("F2") + "m renderer='" + cache.Name + "'");
            return;
        }
        _boneSeen.Add(id);
        _boneEnemies++;
        int n = cache.Bones.Length;
        // v0.13.3: bones= reports the bones that survive the prop/cloth filter, so it drops with the filter.
        _boneTotal += n - cache.Dropped;
        for (int i = 0; i < n; i++)
        {
            int p = cache.Parent[i];
            // v0.13.3: an ORPHAN bone (its parent transform is not in the mesh's bones array) is NEVER
            // bridged to a common ancestor - that is exactly the fan/cluster the user saw. Skip it; the
            // per-mesh count is logged as SKELETON_SKIP reason=orphan-bone at cache build time.
            if (p < 0) continue;
            // v0.13.3: a prop/cloth/weapon/ik/helper bone is not part of the figure - skip its segment.
            if (cache.Skip[i] || cache.Skip[p]) continue;
            if (majorOnly && cache.Depth[i] > 6 && !cache.Keep[i]) continue;
            var a = cache.Bones[p];
            var b = cache.Bones[i];
            if (a == null || b == null) continue;
            Vector3 wa, wb;
            try { wa = a.position; wb = b.position; } catch { continue; }
            var pa = cam.WorldToScreenPoint(wa);
            var pb = cam.WorldToScreenPoint(wb);
            if (pa.z <= 0f || pb.z <= 0f) continue;
            if (!OnScreenPx(pa) && !OnScreenPx(pb)) continue;
            if (_boneBuild.Count >= MaxBoneSegs) return;
            // v0.13.2 CRITICAL: Unity's WorldToScreenPoint is BOTTOM-left origin, ImGui's draw list is
            // TOP-left - the ESP's boxes flip Y (Screen.height - y) and the skeleton did not, which is exactly
            // the reported "clusters floating below/away that slide vertically as the camera pitches".
            float y0 = (Screen.height - pa.y) * _boneSy;
            float y1 = (Screen.height - pb.y) * _boneSy;
            _boneBuild.Add(new BoneSeg
            {
                X0 = pa.x * _boneSx, Y0 = y0, X1 = pb.x * _boneSx, Y1 = y1, Col = col,
            });
            _boneSegsDrawn++;
            // v0.13.2: one projection line per enemy (throttled) so the spaces can be compared directly.
            if (i == 0)
                if (Plugin.ShouldLog("SKELETON_DBG", 10.0))
                    Plugin.Heartbeat("SKELETON_DBG", "id=" + id + " bone='" + SafeName(b) + "' world=(" +
                    wa.x.ToString("F1") + "," + wa.y.ToString("F1") + "," + wa.z.ToString("F1") + ") screen=(" +
                    pa.x.ToString("F0") + "," + pa.y.ToString("F0") + "," + pa.z.ToString("F1") + ") flipped=(" +
                    (pa.x * _boneSx).ToString("F0") + "," + y0.ToString("F0") + ") camPos=(" +
                    cam.transform.position.x.ToString("F1") + "," + cam.transform.position.y.ToString("F1") + "," +
                    cam.transform.position.z.ToString("F1") + ") scale=(" + _boneSx.ToString("F2") + "," + _boneSy.ToString("F2") + ")");
        }
    }

    private static BoneCache GetBoneCache(int id, NewPlayerObject o, float now)
    {
        try
        {
            var root = o.gameTrans;
            IntPtr rootPtr = GameApi.Ptr(root);
            if (_boneCache.TryGetValue(id, out var c) && now < c.NextValidate &&
                c.RootPtr == rootPtr && c.Bones != null && c.Bones.Length > 0 && GameApi.Alive(c.Bones[0]))
            {
                _boneCacheHits++;   // v0.20.2: same live root AND the first cached bone is still alive
                return c;
            }
            // v0.13.1: the v0.10.0 code took the FIRST SkinnedMeshRenderer, which on this build is often a
            // small accessory/effect mesh - that is why the skeleton collapsed to one short line. Enumerate
            // EVERY renderer, log the candidates once per enemy (SKELETON_CAND) and keep the BODY mesh: the
            // one with the most bones (and, after validation, a non-degenerate world extent).
            var arr = root == null ? null : root.GetComponentsInChildren<SkinnedMeshRenderer>();
            if (arr == null || arr.Length == 0) { if (c != null) _boneCache.Remove(id); return null; }
            SkinnedMeshRenderer smr = null;
            int bestBones = -1;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < arr.Length; i++)
            {
                var r = arr[i];
                if (r == null) continue;
                int bn = 0;
                try { var bb = r.bones; bn = bb == null ? 0 : bb.Length; } catch { }
                if (sb.Length < 400)
                    sb.Append(" [").Append(i).Append("] name='").Append(SafeName(r)).Append("' bones=").Append(bn).Append(';');
                if (bn > bestBones) { bestBones = bn; smr = r; }
            }
            if (smr == null || bestBones <= 0) { if (c != null) _boneCache.Remove(id); return null; }
            if (Plugin.ShouldLog("SKELETON_CAND", 10.0))
                Plugin.Heartbeat("SKELETON_CAND", "id=" + id + " renderers=" + arr.Length + " picked='" +
                SafeName(smr) + "' bones=" + bestBones + " candidates:" + sb);

            int ident = 0;
            try { ident = smr.GetInstanceID(); } catch { }
            if (c != null && ident != 0 && c.Id == ident) { c.NextValidate = now + 2f; return c; }

            var bones = smr.bones;
            if (bones == null || bones.Length == 0) { if (c != null) _boneCache.Remove(id); return null; }
            var index = new Dictionary<Transform, int>(bones.Length);
            for (int i = 0; i < bones.Length; i++) if (bones[i] != null) index[bones[i]] = i;
            var parent = new int[bones.Length];
            var depth = new byte[bones.Length];
            int orphans = 0;
            for (int i = 0; i < bones.Length; i++)
            {
                parent[i] = -1;
                var b = bones[i];
                if (b == null) continue;
                Transform pt = null;
                try { pt = b.parent; } catch { }
                if (pt == null) continue;
                if (index.TryGetValue(pt, out var pi)) parent[i] = pi;
                else orphans++;   // v0.13.3: the parent is NOT part of the mesh's bone set - never bridged
            }

            // ---- v0.13.3/v0.15.0: the prop filter, the rig-kind filter and the head keep-list -------------
            var skip = new bool[bones.Length];
            var keep = new bool[bones.Length];
            var nameList = new System.Text.StringBuilder();
            var dropList = new System.Text.StringBuilder();
            int dropped = 0, nonBiped = 0;
            // v0.15.0: the picked body mesh mixes the 3ds Max Biped skeleton (Bip001 Head/Neck/Pelvis/Spine/
            // L-R Thigh/Calf/UpperArm/Forearm/Hand/Finger...) with a large set of UNNAMED extras (Bone011,
            // Bone098, ...) that hang off the same mesh - cloth/weapon/attachment/IK helpers. Those extras are
            // what makes the figure read as "limbs sticking out at odd angles / legs splayed" (SKELETON_BONES
            // shows them right next to the Bip001 set). When the mesh carries a Biped rig, ONLY the Biped chain
            // is the figure; everything else is skipped and listed in SKELETON_FILTER.
            bool biped = false;
            for (int i = 0; i < bones.Length && !biped; i++)
            {
                var nm0 = SafeName(bones[i]);
                if (nm0.StartsWith("Bip001", StringComparison.OrdinalIgnoreCase)) biped = true;
            }
            for (int i = 0; i < bones.Length; i++)
            {
                var nm = SafeName(bones[i]);
                if (nameList.Length < 400) nameList.Append(' ').Append(nm);
                if (IsKeepBone(nm)) { keep[i] = true; continue; }   // the head stays, whatever else matches
                if (IsPropBone(nm))
                {
                    skip[i] = true;
                    dropped++;
                    if (dropList.Length < 300) dropList.Append(' ').Append(nm);
                    continue;
                }
                if (biped && !nm.StartsWith("Bip001", StringComparison.OrdinalIgnoreCase))
                {
                    skip[i] = true;
                    dropped++;
                    nonBiped++;
                    if (dropList.Length < 300) dropList.Append(' ').Append(nm);
                }
            }
            for (int i = 0; i < bones.Length; i++)
            {
                int d = 0, cur = i, guard = 0;
                while (cur >= 0 && guard++ < 32) { cur = parent[cur]; if (cur >= 0) d++; }
                depth[i] = (byte)Math.Min(d, 255);
            }
            // v0.13.1: measure the bone extent so a collapsed rig can be rejected before drawing
            float ext = 0f;
            try
            {
                var mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                var mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                int cnt = 0;
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    var wp = bones[i].position;
                    mn = Vector3.Min(mn, wp); mx = Vector3.Max(mx, wp); cnt++;
                }
                if (cnt > 0) ext = (mx - mn).magnitude;
            }
            catch { }
            var nc = new BoneCache { Id = ident, RootPtr = rootPtr, Bones = bones, Parent = parent, Depth = depth,
                Skip = skip, Keep = keep, Dropped = dropped, NonBiped = nonBiped, Biped = biped, Orphans = orphans,
                NextValidate = now + 2f, Extent = ext, Name = SafeName(smr) };
            _boneCache[id] = nc;
            _boneRebuilds++;

            // v0.13.3: name the picked renderer's bones ONCE per mesh (identity key), and report what the
            // prop/cloth filter dropped and how many orphans were skipped. These three lines are the evidence
            // for the filter, so they are emitted exactly once per mesh, not per rebuild.
            if (_boneNamed.Add(id + "|" + nc.Name))
            {
                Plugin.Heartbeat("SKELETON_BONES",
                    "id=" + id + " n=" + bones.Length + " names=[" + nameList.ToString().Trim() + "]");
                if (dropped > 0)
                    Plugin.Heartbeat("SKELETON_FILTER",
                        "id=" + id + " dropped=" + dropped + " biped=" + (biped ? "1" : "0") +
                        " nonBiped=" + nonBiped + " names=[" + dropList.ToString().Trim() + "]");
                if (orphans > 0)
                    Plugin.Heartbeat("SKELETON_SKIP", "reason=orphan-bone n=" + orphans + " id=" + id);

                // v0.15.0: the DRAWN chain (bone -> parent) once per enemy, so a wrong figure is diagnosable
                // from the log alone - an entry appears only for a segment the draw loop will actually emit.
                var chain = new System.Text.StringBuilder();
                int drawnN = 0, shown = 0;
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    int p = parent[i];
                    if (p < 0 || bones[p] == null) continue;
                    if (skip[i] || skip[p]) continue;
                    drawnN++;
                    if (shown < 24)
                    {
                        if (chain.Length > 0) chain.Append(", ");
                        chain.Append(SafeName(bones[i])).Append("->").Append(SafeName(bones[p]));
                        shown++;
                    }
                }
                Plugin.Heartbeat("SKELETON_CHAIN", "id=" + id + " n=" + drawnN +
                    (drawnN > shown ? " shown=" + shown : "") + " [" + chain.ToString() + "]");
            }
            return nc;
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("SKELETON_ERR", "cache: " + e.GetType().Name + ": " + e.Message, 5.0);
            return null;
        }
    }

    /// <summary>v0.13.1: throttled skeleton skip reason (never silent again).</summary>
    private static void SkeletonSkip(string reason, int id, float dist, int bones)
    {
        if (Plugin.ShouldLog("SKELETON_SKIP", 5.0))
            Plugin.Heartbeat("SKELETON_SKIP", "reason=" + reason + " id=" + id + " dist=" + dist.ToString("F1") +
            "m" + (bones >= 0 ? " bones=" + bones : ""));
    }

    private static string SafeName(UnityEngine.Object o)
    {
        try { return o == null ? "?" : o.name; } catch { return "?"; }
    }

    private static bool OnScreenPx(Vector3 screen)
    {
        return screen.x >= 0f && screen.x <= Screen.width && screen.y >= 0f && screen.y <= Screen.height;
    }

    /// <summary>v0.10.0: is the world point inside the camera frustum (used by Skeleton/VisibleOnly)?</summary>
    private static bool OnScreen(Camera cam, Vector3 world)
    {
        try
        {
            var vp = cam.WorldToViewportPoint(world);
            return vp.z > 0f && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f;
        }
        catch { return false; }
    }

    private void PublishBones()
    {
        lock (_sharedLock)
        {
            int n = Math.Min(_boneBuild.Count, _boneShared.Length);
            for (int i = 0; i < n; i++) _boneShared[i] = _boneBuild[i];
            _boneCount = n;
        }
    }

    /// <summary>v0.10.0: stop drawing and drop the cache (drawing only, so nothing else to undo).</summary>
    private void RevertSkeleton(string reason)
    {
        bool had = _skeletonOn || _boneCache.Count > 0 || _boneBuild.Count > 0;
        _skeletonOn = false;
        _boneCache.Clear();
        _boneBuild.Clear();
        PublishBones();
        if (had && !_skeletonRevertLogged)
        {
            _skeletonRevertLogged = true;
            Plugin.Heartbeat("SKELETON", "revert reason=" + reason + " (cache cleared, nothing drawn)");
        }
    }

    private void Publish()
    {
        lock (_sharedLock)
        {
            int n = Math.Min(_build.Count, _shared.Length);
            for (int i = 0; i < n; i++) _shared[i] = _build[i];
            _sharedCount = n;
        }
    }

    private int CatCount(EspCategory c) => _catCounts.TryGetValue(c, out var v) ? v : 0;

    private static uint Col32(Color c) =>
        ((uint)(Mathf.Clamp01(c.a) * 255f) << 24) | ((uint)(Mathf.Clamp01(c.b) * 255f) << 16) |
        ((uint)(Mathf.Clamp01(c.g) * 255f) << 8) | (uint)(Mathf.Clamp01(c.r) * 255f);

    /// <summary>Main thread: geometry + classification for one entity -> one ImGui primitive.
    /// v0.17.0: the boxes/labels/lines/distance switches are PER GROUP - the Enemy category uses the
    /// <c>EspEnemy*</c> set, every other category the <c>EspItem*</c> set.</summary>
    private bool Emit(NewPlayerObject o, Camera cam, float lx, float ly, float sx, float sy)
    {
        if (!Geometry(o, cam, out var rect, out float dist, out var cat)) return false;
        var col = ColorOf(cat);
        bool enemy = cat == EspCategory.Enemy;
        bool boxes = enemy ? Settings.EspEnemyBoxes.Value : Settings.EspItemBoxes.Value;
        bool lines = enemy ? Settings.EspEnemyLines.Value : Settings.EspItemLines.Value;
        bool labels = enemy ? Settings.EspEnemyLabels.Value : Settings.EspItemLabels.Value;
        bool showDist = enemy ? Settings.EspEnemyDistance.Value : Settings.EspItemDistance.Value;
        string label = null;
        if (labels)
        {
            label = RenderText(LabelFor(o, cat));   // v0.30.0: strip #NT#/… at RENDER time
            label += ScrollAdvisor.LabelTag(o, cat);   // v0.48.0: 秘卷标注 / 怪物秘卷标注 (cached per object, "" when off)
            if (showDist) label += $" [{dist:F0}m]";
        }
        if (_build.Count < MaxItems)
            _build.Add(new EspItem
            {
                X0 = rect.x * sx, Y0 = rect.y * sy, X1 = rect.xMax * sx, Y1 = rect.yMax * sy,
                LineFromX = lx * sx, LineFromY = ly * sy,
                Col = Col32(col), Label = label, Box = boxes, Line = lines, LabelOn = labels,
            });
        _catCounts.TryGetValue(cat, out var n);
        _catCounts[cat] = n + 1;
        return true;
    }

    /// <summary>
    /// Main thread: the same entity walk as <see cref="Draw"/>, but instead of drawing it publishes
    /// primitives for the ImGui renderer. Emits the identical ESP_DRAWN / ESP_TYPES lines so log-based
    /// verification keeps working after the migration.
    /// </summary>
    public void CollectImGui()
    {
        var cost = System.Diagnostics.Stopwatch.StartNew();   // ESP_COST
        int visited = 0;
        _namedThisFrame = 0;
        _build.Clear();
        ChestFilterLog();
        VaultEpochCheck();
        if (!_collectLogged)
        {
            _collectLogged = true;
            Plugin.Heartbeat("ESP_IMGUI", $"first collect backend=imgui enabled={Settings.Enabled.Value} " +
                $"esp={Settings.EspEnable.Value} bb={ImGuiBackend.BbWidth}x{ImGuiBackend.BbHeight} inLevel={Plugin.InLevel}");
        }
        try
        {
            if (!Settings.Enabled.Value || !Settings.EspEnable.Value) return;

            var cam = CameraManager.MainCameraCom;
            if (cam == null) return;

            int cap = Math.Max(1, Settings.EspMaxDraw.Value);
            int drawn = 0;
            _catCounts.Clear();
            _dropCounts.Clear();
            _seen.Clear();
            _vaultSeen.Clear();
            _dedup = 0;

            float sx = ImGuiBackend.BbWidth > 0 ? ImGuiBackend.BbWidth / (float)Screen.width : 1f;
            float sy = ImGuiBackend.BbHeight > 0 ? ImGuiBackend.BbHeight / (float)Screen.height : 1f;
            float lx = Screen.width * 0.5f, ly = Screen.height;

            if (Settings.EspEnemies.Value)
            {
                var monsters = NewPlayerManager.GetMonsters();
                if (monsters != null)
                    for (int i = 0; i < monsters.Count && drawn < cap; i++)
                    {
                        var m = monsters[i];
                        if (m == null) continue;
                        visited++;
                        var mcat = Cat(m);
                        Note(m, mcat);
                        try { _seen.Add(m.ObjectID); } catch { }
                        if (mcat != EspCategory.Enemy) continue;
                        if (!Visible(m, cam)) continue;   // v0.30.0: off-screen = no naming/distance work
                        if (Emit(m, cam, lx, ly, sx, sy)) drawn++;
                    }
            }

            var dict = NewPlayerManager.PlayerDict;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (drawn >= cap) break;
                    var o = kv.Value;
                    if (o == null) continue;
                    visited++;
                    var cat = Cat(o);
                    Note(o, cat);
                    try { if (!_seen.Add(o.ObjectID)) { _dedup++; continue; } } catch { }
                    if (!Visible(o, cam)) continue;   // v0.30.0: off-screen = no chest/NPC reads, no label
                    if (SkipOpenedChest(o, cat, cam)) continue;
                    if (SkipDoneNpc(o, cat, cam)) continue;      // v0.23.0
                    if (!Wanted(cat)) continue;
                    if (cat == EspCategory.Drop && !WantedDrop(o)) continue;   // v0.23.0
                    if (Emit(o, cam, lx, ly, sx, sy)) drawn++;
                }
            }

            _drawnLast = drawn;
            VaultMarkerSweep();
            EmitVaultMarkers(cam, lx, ly, sx, sy);
            // v0.33.0 (perf): ShouldLog first - the line calls Monsters()/PlayerDictCount() (game calls) and
            // DropGroups() (allocations), which used to run every frame to be thrown away by the 2 s throttle.
            if (Plugin.ShouldLog("ESP_DRAWN", 2.0))
            Plugin.Heartbeat("ESP_DRAWN",
                $"enemies={CatCount(EspCategory.Enemy)} chests={CatCount(EspCategory.Chest)} " +
                $"drops={CatCount(EspCategory.Drop)} dropGroups=[{DropGroups()}] portals={CatCount(EspCategory.Portal)} " +
                $"other={CatCount(EspCategory.Other)} vault={CatCount(EspCategory.Vault)} npcs={CatCount(EspCategory.Npc)} total={drawn} monsters={Monsters()} playerDict={PlayerDictCount()} " +
                $"labels={drawn} dedup={_dedup} scale={UiScale.Value:F2} path=imgui");

            if (Time.realtimeSinceStartup - _lastTypeCensus >= 10f)
            {
                _lastTypeCensus = Time.realtimeSinceStartup;
                Plugin.Heartbeat("ESP_TYPES",
                    $"fights=[{Top(_ftCounts, 8, k => $"ft={k.Ft}->{k.Cat}")}] " +
                    $"portalClasses=[{Top(_portalKeys, 6, k => $"ft={k.Ft} shape={k.Shape} sid={k.Sid}")}] " +
                    $"vaultShapes=[{Top(_vaultShapes, 6, k => "shape=" + k)}] " +
                    $"chestOpen={_chestOpen}");
                _ftCounts.Clear();
                _portalKeys.Clear();
                _vaultShapes.Clear();
                _chestOpen = 0;
            }
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ESP_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
        finally
        {
            Publish();
            CostLog(cost, visited);   // v0.30.0: ESP_COST ms=.. n=.. named=..
        }
    }

    // ---- v0.17.0 FOV-range circle (screen-fixed) ---------------------------------------------

    /// <summary>
    /// The screen-space radius of the FOV-range circle in backbuffer pixels; &lt;= 0 = do not draw.
    /// Written on the MAIN thread (<see cref="CollectAimCircle"/>), read by the render thread.
    /// </summary>
    internal static float AimCircleRadiusPx;

    /// <summary>
    /// v0.17.0: convert the configured FOV range (the cone around the crosshair) into a screen-space radius
    /// for the fixed centre circle the ImGui path draws. Main thread only (it reads the camera), called from
    /// Plugin.ImGuiTick next to CollectImGui. Publishes &lt;= 0 (i.e. "off") while the feature is off, the
    /// cone is closed, the camera is unusable or the camera FOV is degenerate.
    /// </summary>
    public void CollectAimCircle()
    {
        float radius = 0f, silent = 0f, track = 0f;
        try
        {
            if (Settings.Enabled.Value && Settings.AimDrawFovRange.Value)
            {
                var cam = CameraManager.MainCameraCom;
                if (cam != null)
                {
                    float fov = cam.fieldOfView;
                    if (Settings.AimEnable.Value) radius = ConeRadius(AimFeature.ConeDeg, fov);
                    // v0.34.1: the two shot-redirect FOVs (静默 / 追踪) as their own rings, while those features are on
                    if (SilentAim.On) silent = ConeRadius(SilentAim.FovDeg, fov);
                    if (BulletTracking.On) track = ConeRadius(BulletTracking.FovDeg, fov);
                }
            }
        }
        catch (Exception e)
        {
            radius = 0f; silent = 0f; track = 0f;
            Plugin.HeartbeatThrottled("AIM_CIRCLE_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
        AimCircleRadiusPx = radius;
        SilentCircleRadiusPx = silent;
        TrackCircleRadiusPx = track;
        CollectAimMarks();
    }

    /// <summary>v0.17.0/v0.34.1: the screen radius (backbuffer px) of a cone around the crosshair; 0 when it cannot
    /// be drawn (closed, 89 deg and wider, degenerate camera FOV). A narrow camera FOV is clamped to the screen.</summary>
    private static float ConeRadius(float cone, float fov)
    {
        if (!(cone > 0f) || cone >= 89f || fov < 5f) return 0f;
        float h = ImGuiBackend.BbHeight > 0 ? ImGuiBackend.BbHeight : Screen.height;
        float r = Mathf.Tan(cone * Mathf.Deg2Rad) / Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad) * h * 0.5f;
        float max = Mathf.Max(ImGuiBackend.BbWidth > 0 ? ImGuiBackend.BbWidth : Screen.width,
                              ImGuiBackend.BbHeight > 0 ? ImGuiBackend.BbHeight : Screen.height);
        return r > max ? max : r;
    }

    /// <summary>v0.34.1: the 静默 / 追踪 FOV rings (backbuffer px, &lt;= 0 = off). Main thread writes, render thread reads.</summary>
    internal static float SilentCircleRadiusPx, TrackCircleRadiusPx;

    /// <summary>
    /// v0.34.1 (Aim/DrawAimPoint, 绘制瞄点): where the shared solution sends the shot, in backbuffer px - the live aim
    /// point, and with a lead the intercept point. Written on the MAIN thread once per frame (projection camera,
    /// Unity bottom-left -> ImGui top-left), read by the render thread; a torn pair between two frames only moves a
    /// marker for one frame. Drawing only.
    /// </summary>
    internal static volatile bool AimMarkOn, LeadMarkOn;
    internal static float AimMarkX, AimMarkY, LeadMarkX, LeadMarkY;

    private static void CollectAimMarks()
    {
        bool aimOn = false, leadOn = false;
        try
        {
            if (Settings.Enabled.Value && Settings.AimDrawAimPoint.Value && Plugin.InLevel)
            {
                var sol = Plugin.AimSolutionNow;
                float now = Time.realtimeSinceStartup;
                var cam = PullEngine.ProjectionCamera();
                var camT = PullEngine.CameraTransform();
                if (sol != null && sol.Fresh(now) && cam != null && camT != null)
                {
                    Vector3 live = sol.Live(now);
                    Vector3 aim = sol.AimFrom(camT.position, now, 0f, out var lead);
                    float sx = ImGuiBackend.BbWidth > 0 ? ImGuiBackend.BbWidth / (float)Screen.width : 1f;
                    float sy = ImGuiBackend.BbHeight > 0 ? ImGuiBackend.BbHeight / (float)Screen.height : 1f;
                    var pl = cam.WorldToScreenPoint(live);
                    if (pl.z > 0f)
                    {
                        AimMarkX = pl.x * sx; AimMarkY = (Screen.height - pl.y) * sy;
                        aimOn = true;
                    }
                    if (lead.T > 0f && (aim - live).sqrMagnitude > 0.0025f)
                    {
                        var pa = cam.WorldToScreenPoint(aim);
                        if (pa.z > 0f)
                        {
                            LeadMarkX = pa.x * sx; LeadMarkY = (Screen.height - pa.y) * sy;
                            leadOn = true;
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            aimOn = false; leadOn = false;
            Plugin.HeartbeatThrottled("AIM_MARK_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
        AimMarkOn = aimOn;
        LeadMarkOn = leadOn;
    }

    private static bool Wanted(EspCategory c) => c switch
    {
        EspCategory.Enemy => Settings.EspEnemies.Value,
        EspCategory.Chest => Settings.EspChests.Value,
        EspCategory.Drop => Settings.EspDrops.Value,
        EspCategory.Portal => Settings.EspPortals.Value,
        EspCategory.Other => Settings.EspOther.Value,
        EspCategory.Vault => Settings.EspVault.Value,   // v0.13.0
        EspCategory.Npc => Settings.EspNpcs.Value,     // v0.22.0
        _ => false,
    };

    /// <summary>
    /// v0.23.0: the per-group drop gate, called AFTER <see cref="Wanted"/> in both draw paths and only when
    /// cat == EspCategory.Drop. It also fills the per-frame group counters that ESP_DRAWN reports as
    /// dropGroups=[...]. Fail-open: a read error keeps the drop (an unreadable FightType must never hide loot).
    /// </summary>
    private bool WantedDrop(NewPlayerObject o)
    {
        int ft = 0, shape = 0;
        try { ft = (int)o.FightType; shape = o.Shape; } catch { return true; }
        var kind = EspTables.DropKindOf(ft, shape);
        if (!Settings.DropKindEnabled(kind)) return false;
        _dropCounts.TryGetValue(kind, out var n);
        _dropCounts[kind] = n + 1;
        return true;
    }

    /// <summary>v0.23.0: the non-zero drop-group counts of this frame, e.g. "weapons=1 ammo=4 throw=2".</summary>
    private string DropGroups()
    {
        try
        {
            var parts = new List<string>(12);
            foreach (var kv in _dropCounts) if (kv.Value > 0) parts.Add(ShortKind(kv.Key) + "=" + kv.Value);
            return string.Join(" ", parts);
        }
        catch { return "?"; }
    }

    /// <summary>v0.23.0: the short field name of a DropKind in the ESP_DRAWN line (ASCII, log-only).</summary>
    private static string ShortKind(DropKind k) => k switch
    {
        DropKind.Weapon => "weapons",
        DropKind.Ammo => "ammo",
        DropKind.Throwable => "throw",
        DropKind.Consumable => "drug",
        DropKind.Currency => "cash",
        DropKind.Relic => "relic",
        DropKind.KeyQuest => "keys",
        DropKind.Material => "mat",
        DropKind.Season => "season",
        DropKind.Revive => "revive",
        DropKind.Special => "special",
        DropKind.Unknown => "unknown",
        _ => "none",
    };

    private static Color ColorOf(EspCategory c) => c switch
    {
        EspCategory.Enemy => Settings.Hex(Settings.ColEnemy, Color.red),
        EspCategory.Chest => Settings.Hex(Settings.ColChest, Color.yellow),
        EspCategory.Drop => Settings.Hex(Settings.ColDrop, Color.white),
        EspCategory.Portal => Settings.Hex(Settings.ColPortal, Color.magenta),
        EspCategory.Vault => Settings.Hex(Settings.ColVault, new Color(1f, 0.65f, 0f)),   // v0.13.0: orange
        EspCategory.Npc => Settings.Hex(Settings.ColNpc, new Color(1f, 0.41f, 0.71f)),     // v0.22.0: FF69B4
        _ => Settings.Hex(Settings.ColOther, Color.gray),
    };

    /// <summary>Top-N "key xcount" summary of a counter dictionary (diagnostic only).</summary>
    private static string Top<TKey>(Dictionary<TKey, int> d, int n, Func<TKey, string> name)
    {
        try { return string.Join(" ", d.OrderByDescending(kv => kv.Value).Take(n).Select(kv => $"{name(kv.Key)}x{kv.Value}")); }
        catch { return "?"; }
    }

    private static int Monsters()
    {
        try { var m = NewPlayerManager.GetMonsters(); return m == null ? -1 : m.Count; } catch { return -2; }
    }

    /// <summary>
    /// v0.14.4: the classification the plugin actually uses. EspTables stays PURE DATA (fightType/shape →
    /// category, no config, standalone-compilable); the 金库 policy lives with the config
    /// (Settings.VaultShapeEnabled) and is applied HERE, at the single point every ESP path goes through.
    /// v0.18.0: the gate accepts the DOOR SET {4406, 4419, 4427, 4430}; every other shape falls through to
    /// the fightType classification.
    /// </summary>
    private static EspCategory ClassifyEntity(int fightType, int shape)
    {
        var cat = EspTables.ClassifyEntity(fightType, shape);
        if (cat == EspCategory.Vault && !Settings.VaultShapeEnabled(shape))
            cat = EspTables.Classify(fightType);
        return cat;
    }

    // ---- v0.18.0: the sticky 金库 memory (docs/evidence/vault-shapes-evidence.md 4.2) --------------------------

    /// <summary>
    /// The classification EVERY draw path uses (the four entity loops, <see cref="Geometry"/> and the census
    /// via Note). It is <see cref="ClassifyEntity"/> plus the sticky-vault override: an ObjectID that ever
    /// classified 金库 stays 金库 for as long as it exists, whatever its current (FightType, Shape) is -
    /// shooting a vault open can re-classify or hide the door and the user must keep seeing it. This is also
    /// the only place the memory is filled.
    /// </summary>
    private EspCategory Cat(NewPlayerObject o)
    {
        int ft = 0, shape = 0, id = 0;
        try { ft = (int)o.FightType; shape = o.Shape; id = o.ObjectID; } catch { }
        var cat = ClassifyEntity(ft, shape);
        // v0.30.0: a BOX NPC is a chest, whatever its FightType says. The Peculiar Chest reports the
        // NWARRIOR_NPC_REFRESH family (api-27663057:3660, 33554448), which Classify() maps to Npc and
        // EspTables.NpcName() labels 刷新NPC (EspTables.cs:408) - so it showed up as a refresh NPC. The
        // verdict is cached per entity (one TryCast chain per ObjectID, never per frame).
        if (cat == EspCategory.Npc && id != 0 && IsChestCom(o, id))
        {
            cat = EspCategory.Chest;
            if (_fixCatLines < 10)
            {
                _fixCatLines++;
                Plugin.Heartbeat("ESP_FIXCAT", "id=" + id + " from=npc to=chest shape=" + shape + " ft=" + ft);
            }
        }
        if (id == 0) return cat;
        if (_vaultMarks.TryGetValue(id, out var m))
        {
            _vaultSeen.Add(id);
            m.LastSeen = Time.realtimeSinceStartup;
            m.Gone = false;
            // v0.18.0: keep the remembered position/height FRESH while the id lives - the marker is emitted
            // only after the id is gone, when the position can no longer be read, so it must be the LAST seen.
            try
            {
                var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
                if (anchor != null) { m.Pos = anchor.position; m.Height = Mathf.Max(0.4f, o.height); }
            }
            catch { }
            if (m.Ft != ft || m.Shape != shape)
            {
                m.Ft = ft; m.Shape = shape;
            }
            if (cat != EspCategory.Vault)
            {
                VaultSticky(id, ft, shape, "shape-changed");
                cat = EspCategory.Vault;
            }
        }
        else if (cat == EspCategory.Vault)
        {
            RememberVault(o, id, ft, shape);
        }
        return cat;
    }

    private void RememberVault(NewPlayerObject o, int id, int ft, int shape)
    {
        try
        {
            var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
            if (anchor == null) return;
            var pos = anchor.position;
            if (_vaultMarks.Count >= VaultMarkMax) DropOldestMark();
            _vaultMarks[id] = new VaultMark
            {
                Pos = pos, Height = Mathf.Max(0.4f, o.height), Sid = o.SID, Shape = shape, Ft = ft,
                LastSeen = Time.realtimeSinceStartup,
            };
        }
        catch { }
    }

    private void DropOldestMark()
    {
        int oldest = 0; float t = float.MaxValue;
        foreach (var kv in _vaultMarks) if (kv.Value.LastSeen < t) { t = kv.Value.LastSeen; oldest = kv.Key; }
        if (oldest != 0) _vaultMarks.Remove(oldest);
    }

    /// <summary>v0.18.0: the sticky override or a marker fired (throttled 5 s).</summary>
    private static void VaultSticky(int id, int ft, int shape, string reason)
    {
        if (Plugin.ShouldLog("VAULT_STICKY", 5.0))
            Plugin.Heartbeat("VAULT_STICKY",
            "id=" + id + " ft=" + ft + " shape=" + shape + " reason=" + reason);
    }

    /// <summary>v0.18.0: the per-frame gone detection for the remembered 金库 ids. An id that left PlayerDict
    /// keeps a marker at its last position for the rest of the level (cleared on a level change).</summary>
    private void VaultMarkerSweep()
    {
        if (_vaultMarks.Count == 0) return;
        foreach (var kv in _vaultMarks)
        {
            if (_vaultSeen.Contains(kv.Key)) continue;
            if (VaultIdAlive(kv.Key)) continue;    // exists but was not walked this frame (draw cap / category off)
            var m = kv.Value;
            if (m.Gone) continue;
            m.Gone = true;
            VaultSticky(kv.Key, m.Ft, m.Shape, "gone");
        }
    }

    /// <summary>Is this id still in the game's entity dictionary? A read failure answers "alive" (never declare a
    /// vault gone because of a reflection error).</summary>
    private static bool VaultIdAlive(int id)
    {
        try { var d = NewPlayerManager.PlayerDict; return d == null || d.ContainsKey(id); } catch { return true; }
    }

    /// <summary>v0.18.0: clear the whole memory on a level change (Plugin.LevelEpoch increments on every scene
    /// change), so a marker can never survive into another level.</summary>
    private void VaultEpochCheck()
    {
        try
        {
            int e = Plugin.LevelEpoch;
            if (e == _vaultEpoch) return;
            _vaultEpoch = e;
            if (_vaultMarks.Count > 0)
                Plugin.Heartbeat("VAULT_STICKY", "revert n=" + _vaultMarks.Count + " reason=level-change");
            _vaultMarks.Clear();
            _vaultSeen.Clear();
        }
        catch { }
    }

    /// <summary>v0.18.0: the sticky 金库 marker of one remembered-but-gone id, projected EXACTLY like
    /// <see cref="Geometry"/> (pos ± up*height/2) and pushed through the same EspItem pipeline, respecting the
    /// ITEM group's display flags and the vault colour.</summary>
    private void EmitVaultMarkers(Camera cam, float lx, float ly, float sx, float sy)
    {
        if (!Settings.EspVault.Value) return;
        foreach (var kv in _vaultMarks)
        {
            var m = kv.Value;
            if (!m.Gone || _vaultSeen.Contains(kv.Key)) continue;
            if (!GeometryAt(m.Pos, m.Height, cam, out var rect, out float dist)) continue;
            if (_build.Count >= MaxItems) return;
            string label = null;
            if (Settings.EspItemLabels.Value)
            {
                label = RenderText(CategoryName(EspCategory.Vault));
                if (Settings.EspItemDistance.Value) label += $" [{dist:F0}m]";
            }
            _build.Add(new EspItem
            {
                X0 = rect.x * sx, Y0 = rect.y * sy, X1 = rect.xMax * sx, Y1 = rect.yMax * sy,
                LineFromX = lx * sx, LineFromY = ly * sy,
                Col = Col32(ColorOf(EspCategory.Vault)), Label = label,
                Box = Settings.EspItemBoxes.Value, Line = Settings.EspItemLines.Value,
                LabelOn = Settings.EspItemLabels.Value,
            });
            _catCounts.TryGetValue(EspCategory.Vault, out var n);
            _catCounts[EspCategory.Vault] = n + 1;
        }
    }

    private static int PlayerDictCount()
    {
        try { var d = NewPlayerManager.PlayerDict; return d == null ? -1 : d.Count; } catch { return -2; }
    }

    /// <summary>
    /// Records how one entity is classified (called for every entity the game exposes, before the
    /// category toggles), so `ESP_TYPES` proves the mapping independently of what is drawn.
    /// </summary>
    private void Note(NewPlayerObject o, EspCategory cat)
    {
        try
        {
            int ft = (int)o.FightType;
            var key = (ft, cat);
            _ftCounts.TryGetValue(key, out var n);
            _ftCounts[key] = n + 1;
            if (cat == EspCategory.Portal)
            {
                var pk = (ft, o.Shape, o.SID);
                _portalKeys.TryGetValue(pk, out var p);
                _portalKeys[pk] = p + 1;
            }
            // v0.14.0 (A): which SHAPE the currently-classified vault entities carry, so ESP_TYPES proves the
            // shape mapping (v0.18.0: the accepted set is the DOOR set {4406,4419,4427,4430}).
            // v0.18.0: only a shape that IS a door shape feeds this census - a STICKY vault (Cat override) whose
            // id was re-classified must not make an unrelated shape look like a door; the sticky ones are proven
            // by VAULT_STICKY and counted in ESP_DRAWN's vault= instead.
            if (cat == EspCategory.Vault && EspTables.ClassifyShape(o.Shape) == EspCategory.Vault)
            {
                int vk = o.Shape;
                _vaultShapes.TryGetValue(vk, out var vs);
                _vaultShapes[vk] = vs + 1;
            }
        }
        catch { }
    }

    // ---- v0.18.0: 过滤开过的宝箱 (opened-chest filter, docs/evidence/aim-esp-api-evidence.md 1) ----------------

    /// <summary>v0.18.0: the chest state read once, for both the predicate and its log line. Every field is -1
    /// ("unreadable") unless the read succeeded; nothing here ever throws.</summary>
    private struct ChestState
    {
        public bool Npc;
        public int InteractStatus;   // OCNpcBase 0x50: 2 == INTERACT_STATUS_DONE (api-27663057:3687)
        public int InteractType;     // OCNpcBase 0x4C
        public int IsAniOpen;        // OCNpcBase 0x80
        public int PropInteract;     // PlayerProp.InteractStatus (prop 44)
        public bool Opened;
    }

    /// <summary>
    /// v0.18.0: the opened-chest predicate. FAIL-OPEN - any read failure returns false, so a chest is never
    /// hidden by a reflection error. Route A (primary): o.NPCOPCom (NewPlayerObject 0xD0) . InteractStatus
    /// (OCNpcBase 0x50) == 2 (INTERACT_STATUS_DONE) - the state OCNpcBase.SetInteractionState writes and
    /// OCNpcBase/OCItemBoxNpc.UpdateInteractStatus branch on. Route B (fallback): o.playerProp.InteractStatus
    /// (prop 44), the same route the pull already uses for Dead/HP. Both go through GameApi.GetInst because
    /// Il2CppInterop exposes IL2CPP fields as PROPERTIES (Type.GetField misses them).
    /// </summary>
    private static ChestState ReadChest(NewPlayerObject o)
    {
        var st = new ChestState { InteractStatus = -1, InteractType = -1, IsAniOpen = -1, PropInteract = -1 };
        if (o == null) return st;
        try
        {
            var npc = GameApi.GetInst(o, "NPCOPCom");
            if (npc != null)
            {
                st.Npc = true;
                var s = GameApi.GetInst(npc, "InteractStatus");
                if (s != null) st.InteractStatus = Convert.ToInt32(s);
                var t = GameApi.GetInst(npc, "InteractType");
                if (t != null) st.InteractType = Convert.ToInt32(t);
                var a = GameApi.GetInst(npc, "IsAniOpen");
                if (a != null) st.IsAniOpen = Convert.ToBoolean(a) ? 1 : 0;
                if (st.InteractStatus == 2) st.Opened = true;
            }
        }
        catch { }
        try
        {
            // fallback (1.3): the entity's own prop table mirrors the NPC's interact status
            var p = o.playerProp;
            var s = p != null ? GameApi.GetInst(p, "InteractStatus") : null;
            if (s != null)
            {
                st.PropInteract = Convert.ToInt32(s);
                if (st.PropInteract == 2) st.Opened = true;
            }
        }
        catch { }
        return st;
    }

    /// <summary>
    /// v0.18.0: the opened-chest predicate used by BOTH ESP paths (fail-open: any read failure = NOT opened =
    /// keep drawing). See <see cref="ReadChest"/> for the two routes and their evidence.
    /// </summary>
    private static bool IsOpenedChest(NewPlayerObject o) => ReadChest(o).Opened;

    /// <summary>
    /// v0.18.0: skip an already-opened chest (true = do not draw). Called AFTER Note() and BEFORE Wanted() so
    /// the ESP_TYPES census stays honest - the entity is still counted, it is simply not drawn, and it is NOT
    /// re-categorised.
    /// </summary>
    private bool SkipOpenedChest(NewPlayerObject o, EspCategory cat, Camera cam)
    {
        if (cat != EspCategory.Chest || !Settings.EspFilterOpenedChests.Value) return false;
        int id = 0;
        try { id = o.ObjectID; } catch { }
        ChestState st;
        if (id != 0)
        {
            var e = Ent(id, o);
            if (!e.Probed) Probe(o, e);   // v0.30.0: ONE reflection pass per entity, never per frame
            st = e.St;
        }
        else st = ReadChest(o);
        if (!st.Opened) return false;
        _chestOpen++;
        try
        {
            float dist = -1f;
            var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
            if (cam != null && anchor != null) dist = Vector3.Distance(cam.transform.position, anchor.position);
            if (Plugin.ShouldLog("ESP_CHEST", 5.0))
                Plugin.Heartbeat("ESP_CHEST", "skip reason=opened id=" + o.ObjectID + " ft=" + (int)o.FightType +
                " shape=" + o.Shape + " sid=" + o.SID + " dist=" + dist.ToString("F1") +
                " interactStatus=" + st.InteractStatus + " interactType=" + st.InteractType +
                " isAniOpen=" + st.IsAniOpen);
        }
        catch { }
        return true;
    }

    /// <summary>
    /// v0.23.0: skip an NPC that already reported its interaction as DONE (true = do not draw). Trigger:
    /// <c>OCNpcBase.InteractStatus == 2</c> (api-27663057:3687 - SetInteractionState splits the packed server
    /// value into InteractType/InteractStatus, and OCNpcBase..ctor starts every NPC at PEND=1, so 2 is a real
    /// "finished" state). Sticky per ObjectID for the rest of the level, cleared on a Plugin.LevelEpoch change,
    /// bounded at <see cref="NpcDoneMax"/>. FAIL-OPEN: any read failure keeps drawing. Only EspCategory.Npc is
    /// affected - chests/portals keep using <see cref="SkipOpenedChest"/>.
    /// [OPEN] whether the plain 行脚商/工匠 shops ever reach DONE (only OCNpcShopNpc-derived RELIC was proven to
    /// branch on it) - docs/evidence/npc-ui-evidence.md 3.3/6.1. The ESP_NPC probe carries status=/type= to settle it.
    /// </summary>
    private bool SkipDoneNpc(NewPlayerObject o, EspCategory cat, Camera cam)
    {
        if (cat != EspCategory.Npc) return false;
        try
        {
            if (_npcDoneEpoch != Plugin.LevelEpoch)
            {
                _npcDoneEpoch = Plugin.LevelEpoch;
                _npcDone.Clear();                       // a new level = new NPC instances
            }
            int id = o.ObjectID;
            if (id == 0) return false;
            if (_npcDone.Contains(id)) return true;     // sticky while the id lives
            var e = Ent(id, o);                         // v0.30.0: cached, one reflection pass per entity
            if (!e.Probed) Probe(o, e);
            var st = e.St;
            if (st.InteractStatus != 2) return false;   // DONE only; unreadable (-1) = keep drawing
            if (_npcDone.Count < NpcDoneMax) _npcDone.Add(id);
            float now = Time.realtimeSinceStartup;
            if (now >= _npcDoneNext && _npcDoneLines < 200)
            {
                _npcDoneNext = now + 5f;
                _npcDoneLines++;
                float dist = -1f;
                var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
                if (cam != null && anchor != null) dist = Vector3.Distance(cam.transform.position, anchor.position);
                Plugin.Heartbeat("ESP_NPC_DONE", "hide id=" + id + " ft=" + (int)o.FightType +
                    " shape=" + o.Shape + " sid=" + o.SID + " interactStatus=" + st.InteractStatus +
                    " interactType=" + st.InteractType + " propInteract=" + st.PropInteract +
                    " dist=" + dist.ToString("F1") + "m");
            }
            return true;
        }
        catch { return false; }                         // never hide because of a reflection error
    }

    /// <summary>v0.18.0: one un-throttled ESP_CHEST filter=on|off line when the toggle changes (and once on the
    /// first frame, so the log proves the reader is alive).</summary>
    private void ChestFilterLog()
    {
        try
        {
            bool on = Settings.EspFilterOpenedChests.Value;
            if (_chestFilterSet && on == _chestFilterOn) return;
            _chestFilterSet = true;
            _chestFilterOn = on;
            Plugin.Heartbeat("ESP_CHEST", "filter=" + (on ? "on" : "off"));
        }
        catch { }
    }

    /// <summary>
    /// v0.7.0 — the world->screen geometry for one entity (<see cref="CollectImGui"/>; the IMGUI fallback renderer
    /// that shared it was removed in v0.33.0). Main thread only (calls the camera).
    /// </summary>
    private bool Geometry(NewPlayerObject o, Camera cam, out Rect rect, out float dist, out EspCategory cat)
    {
        rect = default;
        dist = 0f;
        cat = EspCategory.Other;

        if (o.IsHide) return false;

        Transform anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
        if (anchor == null) return false;
        Vector3 pos = anchor.position;

        if (!GeometryAt(pos, o.height, cam, out rect, out dist)) return false;

        cat = Cat(o);
        return true;
    }

    /// <summary>
    /// v0.18.0: the world->screen box of a POSITION + height, factored out of <see cref="Geometry"/> so the
    /// sticky 金库 markers (which have no NewPlayerObject any more) project EXACTLY like a live entity:
    /// pos ± up*height/2, Y flipped from Unity's bottom-left origin, box height clamped to UiScale.S(8) px.
    /// </summary>
    private static bool GeometryAt(Vector3 pos, float height, Camera cam, out Rect rect, out float dist)
    {
        rect = default;
        dist = 0f;

        Vector3 eye = cam.transform.position;
        dist = Vector3.Distance(eye, pos);
        if (dist > Settings.EspMaxDistance.Value) return false;

        float half = Math.Max(0.4f, height * 0.5f);
        Vector3 up = Vector3.up * half;
        Vector3 sb = cam.WorldToScreenPoint(pos - up);
        Vector3 st = cam.WorldToScreenPoint(pos + up);
        if (sb.z <= 0f || st.z <= 0f) return false;   // behind the camera

        float top = Screen.height - st.y;
        float bot = Screen.height - sb.y;
        float h = Mathf.Abs(bot - top);
        float minBox = UiScale.S(8f);
        if (h < minBox) h = minBox;
        float w = Math.Max(minBox, h * 0.5f);
        rect = new Rect(sb.x - w * 0.5f, Math.Min(top, bot), w, h);
        return true;
    }

    /// <summary>
    /// v0.22.0: 宝叔 vs 行脚商, best-effort. <c>OCShopNpc.isSurvivalLevel</c> (private bool, 0x98) is read
    /// through <c>o.NPCOPCom</c> + <c>TryCast&lt;OCNpc.OCShopNpc&gt;</c> (the base proxy does not expose the
    /// derived field - docs/evidence/npc-entities-evidence.md 6.1). Any read failure returns false, i.e. 行脚商
    /// (fail-open). The prologue 宝叔 (龙陵墓穴准备室) stays 行脚商 - [OPEN].
    /// </summary>
    private static bool IsSurvivalShop(NewPlayerObject o)
    {
        try
        {
            var npc = GameApi.GetInst(o, "NPCOPCom");
            if (npc is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b)
            {
                var shop = b.TryCast<OCNpc.OCShopNpc>();
                if (shop != null) return GameApi.Bool(GameApi.GetInst(shop, "isSurvivalLevel"));
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// v0.22.0: one throttled <c>ESP_NPC</c> line per 2 s for an NPC entity, so a live session can settle
    /// (a) whether the survivor-mode peddler reports <c>survival=1</c>, (b) what <c>duckSkinSid</c> is, and
    /// (c) v0.23.0 - what <c>InteractStatus</c>/<c>InteractType</c> an NPC reports before/after its first
    /// interaction (the ESP_NPC_DONE filter keys on status=2; plain shops are [OPEN], see
    /// docs/evidence/npc-ui-evidence.md 3.3). Read-only probe; it never changes a label or any game state.
    /// </summary>
    private void NpcProbe(NewPlayerObject o, int ft, int shape, int sid)
    {
        float now = Time.realtimeSinceStartup;
        if (now < _npcProbeNext) return;
        _npcProbeNext = now + 2f;
        bool survival = false;
        int duck = -1;
        string cls = "?";
        var st = ReadChest(o);   // -1 = unreadable for every field (fail-open, same reader as the filter)
        try
        {
            var npc = GameApi.GetInst(o, "NPCOPCom");
            if (npc != null)
            {
                cls = npc.GetType().Name;
                if (npc is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b)
                {
                    var shop = b.TryCast<OCNpc.OCShopNpc>();
                    if (shop != null)
                    {
                        cls = "OCShopNpc";
                        survival = GameApi.Bool(GameApi.GetInst(shop, "isSurvivalLevel"));
                        duck = GameApi.I(GameApi.GetInst(shop, "duckSkinSid"));
                    }
                }
            }
        }
        catch { }
        Plugin.Heartbeat("ESP_NPC", "id=" + o.ObjectID + " ft=" + ft + " shape=" + shape + " sid=" + sid +
            " status=" + st.InteractStatus + " type=" + st.InteractType +
            " survival=" + (survival ? 1 : 0) + " duck=" + duck + " cls=" + cls);
    }

    private static string CategoryName(EspCategory cat) =>
        UiLanguage.English ? EspTables.DefaultLabelEn(cat) : EspTables.DefaultLabel(cat);

    private string LabelFor(NewPlayerObject o, EspCategory cat)
    {
        int sid = o.SID;
        int ft = (int)o.FightType;
        int shape = o.Shape;
        // v0.22.0/v0.23.0: one throttled NPC probe so the prologue 宝叔 vs 行脚商 case can be settled from a live
        // session (docs/evidence/npc-entities-evidence.md 6.1) and the DONE filter can be observed (status=/type=).
        // Log only; it never changes the label.
        if (cat == EspCategory.Npc) NpcProbe(o, ft, shape, sid);
        // v0.25.0: drops take their OWN path and their own caches. The shared _nameCache below is keyed by the
        // ENTITY sid - for a drop that is the drop shape/type id, so two different weapons in one level would
        // collide on one key and the first resolved name would be reused for every pile. DropLabel resolves the
        // item SID (DropFirstItemSID / WeaponInfo.SID / CurItemID / entity SID), caches per ObjectID and per
        // item SID, and always returns a non-empty string (the family label when the switch is off or the name
        // cannot be resolved). It never throws, so a broken drop can never take the other categories down.
        if (cat == EspCategory.Drop) return DropLabel(o, ft, shape);
        // v0.13.3: the cache key includes the CATEGORY. Two different entities can share a SID (the portal and
        // the vault door both report sid=1001), and their labels differ - a shared key would return the wrong
        // one (e.g. 传送门 for the vault door).
        // v0.22.0: it also includes the SHAPE - the same SID with a different model/skin can be a different NPC.
        long key = sid > 0 ? ((long)sid << 24) | ((uint)(shape & 0xFFFF) << 8) | (byte)cat : 0L;
        bool english = UiLanguage.English;
        if (english && key != 0L) key |= long.MinValue; // The sign bit is unused by the SID, shape and category.
        if (key != 0L && _nameCache.TryGetValue(key, out var cached)) return cached;
        _namedThisFrame++;   // ESP_COST named= counts REAL resolutions (cache misses) only

        // v0.22.0: the pure NPC-name table runs BEFORE the ItemData/RelicData lookups - an NPC SID must never
        // be resolved as a weapon or a relic. Empty = not an NPC -> the existing data-table path below.
        // v0.30.0: a CHEST never takes an NPC name. The Peculiar Chest reports the NWARRIOR_NPC_REFRESH family
        // (api-27663057:3660) and would otherwise be labelled 刷新NPC (EspTables.cs:408) - a chest that DOES carry
        // an NPC-name row is exactly that misclassified special chest, so it gets 特殊宝箱. A real refresh NPC
        // has no box component, keeps EspCategory.Npc and keeps its 刷新NPC name.
        string name = english ? EspTables.NpcNameEn(ft, shape) : EspTables.NpcName(ft, shape);
        if (cat == EspCategory.Chest && !string.IsNullOrEmpty(name))
            name = english ? "Special chest" : "特殊宝箱";
        // 宝叔 is best-effort: the only static row is fightnpc_3020 id 1065 (幸存者-宝叔, BaseID 1005 = 商店) and
        // the mode flag cannot separate the prologue instance - see the [OPEN] note in features.md.
        if (name == (english ? "Peddler" : "行脚商") && ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_SHOP && IsSurvivalShop(o))
            name = english ? "Uncle Bao" : "宝叔";

        // Data-table lookups go through lazy Singleton<T>.instance initialisers (MonsterGalleryData). Those must never
        // run during boot, so they are attempted only once a real level scene is active; otherwise we use the static
        // label.
        // v0.36.4: ONLY an enemy is looked up by its SID. Every other entity that reaches this point (chest / portal /
        // NPC / vault / other) carries a FIGHTNPC or build row id, not an item id - the ItemData/RelicData lookup that
        // used to run here named the act-1 clear chest (fightnpc 1003 「【第一幕】通关金爵宝箱」) after weapon 1003 穹虹
        // (weapondata.json "1003"), drawn as "?虹" (docs/evidence/chest-label-font-smallmob-evidence.md 1). Drops
        // have their own resolver (DropLabel) and never come here.
        if (string.IsNullOrEmpty(name) && Plugin.InLevel && cat == EspCategory.Enemy)
        {
            try
            {
                var gallery = GameApi.GetStatic("MonsterGalleryData", "instance");
                if (gallery != null)
                {
                    var cfg = GameApi.CallInst(gallery, "GetMonsterConfigData", sid);
                    name = GameApi.GetInst(cfg, "Name") as string;
                }
            }
            catch (Exception e) { GameApi.Warn("ESP label: " + e.Message); }
        }

        // v0.13.3: the label fallback must use the RESOLVED category, not the FightType. The vault door's
        // FightType (268435713) classifies as Other, so DefaultLabel(ft) returned 其他 while the box was
        // drawn in the orange vault colour; the category (shape precedence) is 金库.
        if (string.IsNullOrEmpty(name)) name = english ? EspTables.DefaultLabelEn(cat) : EspTables.DefaultLabel(cat);
        if (string.IsNullOrEmpty(name)) name = cat.ToString();
        // v0.17.0: the vault label is just 金库 again (the per-shape #<shape> suffix is gone); the shape
        // census that proved the mapping stays in ESP_TYPES (vaultShapes=[...]).
        if (key != 0L) _nameCache[key] = name;
        return name;
    }

    // ============================================================================================
    // v0.25.0: 掉落物名称 — the real item name instead of the 掉落 family label.
    // Everything below is read-only reflection through GameApi; every read is guarded, and the public entry
    // point (DropLabel) always returns a NON-EMPTY string, so a failed resolution can never blank a label or
    // throw into the other ESP categories.
    // ============================================================================================

    /// <summary>
    /// v0.25.0: the label for one ground drop. With <c>Settings.EspDropItemNames</c> ON it returns the real
    /// item name (e.g. 青鸾 / 大号弹) truncated to ~18 characters; OFF, not in a level, or unresolved returns
    /// the family label from <see cref="EspTables.DefaultLabel(EspCategory)"/> (掉落) - never "" and never null.
    /// </summary>
    private string DropLabel(NewPlayerObject o, int ft, int shape)
    {
        string fallback = CategoryName(EspCategory.Drop);
        if (string.IsNullOrEmpty(fallback)) fallback = UiLanguage.T("掉落", "Drop");
        try
        {
            if (!Settings.EspDropItemNames.Value) return fallback;   // user turned the names off -> 统称
            // The data-table singletons are lazy: never touch them outside a real level (same rule as the
            // ItemData/RelicData lookups in LabelFor).
            if (!Plugin.InLevel) return fallback;
            // v0.30.0: a CHEST must never take a drop's item name (a red-gold chest showed 玉追龙). The box
            // component is the decisive discriminator: a chest that also classifies as a drop (shape
            // precedence) or carries a DropOPCom falls back to the family label. Cached per ObjectID.
            if (HasChestCom(o))
            {
                DropMismatch(o, ft, shape, 0, 0, "chest-com");
                return fallback;
            }
            string name = DropNameFor(o, ft, shape);
            if (string.IsNullOrEmpty(name)) return fallback;
            return TruncLabel(name, DropLabelChars);
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ESP_NAME_ERR", e.GetType().Name + ": " + e.Message, 5.0);
            return fallback;
        }
    }

    /// <summary>
    /// v0.25.0: per-entity cache around <see cref="ResolveDropName"/>. A drop's item never changes while the
    /// entity lives, so the whole resolution (including the one game call it needs) runs ONCE per ObjectID;
    /// the cache is dropped on a <see cref="Plugin.LevelEpoch"/> change and bounded. The (sid, shape) pair is
    /// re-checked on every hit, so a recycled ObjectID can never inherit the previous drop's name.
    /// </summary>
    private string DropNameFor(NewPlayerObject o, int ft, int shape)
    {
        int sid = 0, id = 0;
        try { sid = o.SID; } catch { }
        try { id = o.ObjectID; } catch { }
        if (_dropNameEpoch != Plugin.LevelEpoch)
        {
            _dropIdent.Clear();
            _dropNameEpoch = Plugin.LevelEpoch;
        }
        if (id != 0 && _dropIdent.TryGetValue(id, out var hit) && hit.Sid == sid && hit.Shape == shape)
            return hit.Name;
        string name = ResolveDropName(o, sid, shape, ft, out int itemSid);
        if (id != 0)
        {
            if (_dropIdent.Count >= DropIdentMax) _dropIdent.Clear();   // bounded; entries rebuild on demand
            _dropIdent[id] = new DropIdent { Sid = sid, Shape = shape, ItemSid = itemSid, Name = name };
        }
        return name;
    }

    /// <summary>
    /// v0.25.0 r2: resolve a drop's name. The first live session proved <c>DataHelper.ItemData.instance</c> was
    /// NOT reachable through GameApi (<c>ESP_NAME_API unavailable</c>, 13 <c>ESP_NAME_MISS</c>), so the chain no
    /// longer starts there: it walks the ENTITY first, then asks the dataclass table.
    /// Levels, each in its OWN try/catch, first success wins (no level can abort another):
    ///   L1 curitem    <c>NewPlayerObject.CurItemID</c> (api-27663057:2063) -> <c>ItemManager.GetItemByID</c>
    ///                 (1219177) / <c>GetItemByIDWithHero</c> (1219180) -> <c>ItemObject</c> (941889: it has
    ///                 NO Name - fields are ItemID 941892 / Shape 941893 / SID 941894 / SIProp 941898 ->
    ///                 <c>NewItemProp.SID</c> 903860)
    ///   L2 dropcom    <c>OCDropBase.WeaponInfo</c> (1161095, reached via <c>NewPlayerObject.DropOPCom</c>
    ///                 941957) and <c>DropFirstItemSID</c> (1161138, getter RVA 0xFEB0D0 = 1161155)
    ///   L3 entitysid  the entity SID itself (already the item SID for the ammo/consumable families)
    /// Table: <c>DataHelper.ItemData</c> (1474981) <c>GetWeaponData</c> 1475025 / <c>GetItemData</c> 1475010 /
    /// <c>GetRareItemData</c> 1475046 / <c>GetKeyItemDataByShape</c> 1475043 -> <c>itemdataclass.Name</c>
    /// 1478824; then <c>DataHelper.RelicData.GetRelicData</c> (1476185) -> <c>relicdataclass.Name</c> 1478889.
    /// [OBSERVED] <c>ItemManager</c> has NO static config lookup in this build (api-27663057:1624-1669 is all
    /// inventory/bullet management; <c>GetWeaponType(int)</c> returns an int, not a dataclass), and neither
    /// <c>ItemObject</c> nor <c>NewItemProp</c> carries a Name - so the dataclass table stays the only name
    /// source and is now reached through <see cref="ResolveSingleton"/> instead of GameApi.GetStatic.
    /// </summary>
    private string ResolveDropName(NewPlayerObject o, int sid, int shape, int ft, out int itemSid)
    {
        itemSid = 0;
        int tried = 0;
        string reason = "no-name";
        // v0.30.0: only a WEAPON drop may use the weapon-specific sources (CurItemID / WeaponInfo). A chest
        // whose shape classifies as a drop must never inherit a weapon name (the user saw 玉追龙 on a chest),
        // and every accepted SID must be CORROBORATED by another readable field of the same entity.
        bool weaponKind = EspTables.DropKindOf(ft, shape) == DropKind.Weapon;
        int curItemId = 0, weaponSid = 0;
        object drop = null, wi = null;
        try { curItemId = GameApi.I(GameApi.GetInst(o, "CurItemID")); } catch { }
        try
        {
            drop = GameApi.GetInst(o, "DropOPCom");
            if (drop != null)
            {
                wi = GameApi.GetInst(drop, "WeaponInfo");
                if (wi != null) weaponSid = GameApi.I(GameApi.GetInst(wi, "SID"));
            }
        }
        catch { }

        // ---- L1: the item instance the drop carries (weapon drops only) ----------------------------
        if (weaponKind && curItemId > 0)
        {
            try
            {
                tried++;
                object item = GameApi.CallStatic("ItemManager", "GetItemByID", curItemId);
                if (item == null) item = GameApi.CallStatic("ItemManager", "GetItemByIDWithHero", curItemId, 0);
                int itemId = 0;
                try { itemId = GameApi.I(GameApi.GetInst(item, "ItemID")); } catch { }
                string nm = NameFromItemObject(item, shape, out int isid, ref reason);
                if (nm != null)
                {
                    if (Corroborated(isid, sid, weaponSid, curItemId, itemId))
                    {
                        itemSid = isid;
                        NameApi("bound level=curitem table=" + _tableHow + " sid=" + isid + " name=" + nm);
                        return nm;
                    }
                    DropMismatch(o, ft, shape, sid, isid, "curitem");
                }
            }
            catch (Exception e) { reason = "err:" + e.GetType().Name; }
        }

        // ---- L2a: OCDropBase.WeaponInfo (weapon drops only; it IS the entity's own weapon) --------
        if (weaponKind && wi != null)
        {
            try
            {
                tried++;
                string nm = NameFromItemObject(wi, shape, out int isid, ref reason);
                if (nm != null)
                {
                    itemSid = isid;
                    NameApi("bound level=weaponinfo table=" + _tableHow + " sid=" + isid + " name=" + nm);
                    return nm;
                }
            }
            catch (Exception e) { reason = "err:" + e.GetType().Name; }
        }

        // ---- L2b: DropFirstItemSID (any drop kind; must agree with the entity) ---------------------
        try
        {
            int df = drop != null ? GameApi.I(GameApi.GetInst(drop, "DropFirstItemSID")) : 0;
            if (df > 0)
            {
                tried++;
                string nm = NameBySid(df, shape, ref reason);
                if (nm != null)
                {
                    if (weaponKind || df == sid || df == weaponSid)
                    {
                        itemSid = df;
                        NameApi("bound level=dropfirstsid table=" + _tableHow + " sid=" + df + " name=" + nm);
                        return nm;
                    }
                    DropMismatch(o, ft, shape, sid, df, "dropfirstsid");
                }
            }
        }
        catch (Exception e) { reason = "err:" + e.GetType().Name; }

        // ---- L3: the entity SID itself (its own field -> always self-consistent) -------------------
        if (sid > 0)
        {
            try
            {
                tried++;
                string nm = NameBySid(sid, shape, ref reason);
                if (nm != null)
                {
                    itemSid = sid;
                    NameApi("bound level=entitysid table=" + _tableHow + " sid=" + sid + " name=" + nm);
                    return nm;
                }
            }
            catch (Exception e) { reason = "err:" + e.GetType().Name; }
        }

        NameApi("unavailable tried=" + tried + " reason=" + reason);
        NameMiss(sid, ft, shape, tried);
        return null;
    }

    /// <summary>
    /// v0.30.0: a resolved SID is only trusted when ANOTHER field of the same entity agrees with it - the
    /// entity's own SID, the drop's WeaponInfo.SID, or the item instance id (CurItemID == ItemObject.ItemID).
    /// This is what stops a chest/scenery entity from borrowing a weapon name.
    /// </summary>
    private static bool Corroborated(int used, int entSid, int weaponSid, int curItemId, int itemId)
    {
        if (used <= 0) return false;
        if (used == entSid) return true;
        if (used == weaponSid) return true;
        return curItemId > 0 && itemId > 0 && curItemId == itemId;
    }

    /// <summary>v0.30.0: one throttled ESP_DROP_MISMATCH line (5 s, <= 20 per session).</summary>
    private void DropMismatch(NewPlayerObject o, int ft, int shape, int sid, int itemId, string reason)
    {
        if (_mismatchLines >= 20) return;
        float now = Time.realtimeSinceStartup;
        if (now < _mismatchNext) return;
        _mismatchNext = now + 5f;
        _mismatchLines++;
        int id = 0;
        try { id = o.ObjectID; } catch { }
        Plugin.Heartbeat("ESP_DROP_MISMATCH", "id=" + id + " ft=" + ft + " shape=" + shape +
            " sid=" + sid + " itemId=" + itemId + " reason=" + reason);
    }

    /// <summary>
    /// v0.25.0 r2: name of an <c>ItemObject</c>. It has no <c>Name</c> in this build (api-27663057:1670-1685),
    /// so the value is looked up from its SID; the direct <c>Name</c> read stays first so a future build that
    /// adds one is used for free. <c>SIProp.SID</c> (the runtime item prop) is the last try.
    /// </summary>
    private string NameFromItemObject(object item, int shape, out int itemSid, ref string reason)
    {
        itemSid = 0;
        if (item == null) { reason = "no-item"; return null; }

        try
        {
            string direct = GameApi.GetInst(item, "Name") as string;
            if (!string.IsNullOrEmpty(direct))
            {
                try { itemSid = GameApi.I(GameApi.GetInst(item, "SID")); } catch { }
                return direct.Trim();
            }
        }
        catch { }

        try
        {
            int s = GameApi.I(GameApi.GetInst(item, "SID"));
            if (s > 0)
            {
                string nm = NameBySid(s, shape, ref reason);
                if (nm != null) { itemSid = s; return nm; }
            }
        }
        catch { }

        try
        {
            int s2 = GameApi.I(GameApi.GetInst(GameApi.GetInst(item, "SIProp"), "SID"));
            if (s2 > 0)
            {
                string nm = NameBySid(s2, shape, ref reason);
                if (nm != null) { itemSid = s2; return nm; }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// v0.25.0 r2: item SID -> localized name, cached for the session (one dataclass lookup per distinct item,
    /// no per-frame reflection). A miss is cached as "" ONLY when the table was actually reachable, so an early
    /// call (tables still loading) cannot poison the cache. <paramref name="reason"/> is refined to
    /// <c>no-method</c> (table unreachable) or <c>no-name</c> (lookups ran, nothing returned).
    /// </summary>
    private string NameBySid(int sid, int shape, ref string reason)
    {
        int key = sid > 0 ? sid : (shape > 0 ? ShapeNameKey | (shape & 0x3FFFFFF) : 0);
        if (key != 0 && _dropNameById.TryGetValue(key, out var cached))
            return cached.Length == 0 ? null : cached;

        string name = null;
        bool tableUp = false;
        try
        {
            var items = ItemTable();
            if (items != null)
            {
                tableUp = true;
                if (sid > 0)
                {
                    name = DataName(GameApi.CallInst(items, "GetWeaponData", sid));
                    if (name == null) name = DataName(GameApi.CallInst(items, "GetItemData", sid));
                    if (name == null) name = DataName(GameApi.CallInst(items, "GetRareItemData", sid));
                }
                if (name == null && shape > 0)
                    name = DataName(GameApi.CallInst(items, "GetKeyItemDataByShape", shape));
            }
            if (name == null && sid > 0)
            {
                var relics = RelicTable();
                if (relics != null) name = DataName(GameApi.CallInst(relics, "GetRelicData", sid));
            }
        }
        catch (Exception e) { reason = "err:" + e.GetType().Name; }

        if (name == null && (reason == "no-name" || reason == "no-item"))
            reason = tableUp ? "no-name" : _tableHow;

        if (key != 0 && tableUp && _dropNameById.Count < DropNameMax)
            _dropNameById[key] = name ?? string.Empty;
        return name;
    }

    /// <summary>v0.25.0 r2: the <c>DataHelper.ItemData</c> singleton (cached; retried at most every 5 s).</summary>
    private object ItemTable()
    {
        if (_itemTable != null) return _itemTable;
        float now = Time.realtimeSinceStartup;
        if (now < _tableNext) return null;
        _tableNext = now + 5f;
        string how;
        _itemTable = ResolveSingleton("DataHelper.ItemData", out how);
        _tableHow = how;
        return _itemTable;
    }

    /// <summary>v0.25.0 r2: the <c>DataHelper.RelicData</c> singleton (cached; best effort).</summary>
    private object RelicTable()
    {
        if (_relicTable != null) return _relicTable;
        string how;
        _relicTable = ResolveSingleton("DataHelper.RelicData", out how);
        return _relicTable;
    }

    /// <summary>
    /// v0.25.0 r2: reach a <c>Singleton&lt;T&gt;</c> data module. ROOT CAUSE of the live
    /// <c>ESP_NAME_API unavailable</c>: the accessor is the static property <c>instance</c> (and <c>Instance</c>)
    /// declared on the generic BASE type (<c>Singleton&lt;T&gt;</c>, api-27663057:3690), and
    /// <c>Type.GetProperty(name, Static|Public|NonPublic)</c> never returns an INHERITED static member - that
    /// needs <see cref="BindingFlags.FlattenHierarchy"/>, which <see cref="GameApi"/> does not pass. So this
    /// walks the base chain with FlattenHierarchy, then reads the raw <c>s_instance</c> static field on the
    /// declaring type, and only then falls back to GameApi.GetStatic.
    /// <paramref name="how"/> = prop | field | gameapi | no-type | no-method.
    /// </summary>
    internal static object ResolveSingleton(string typeName, out string how)   // v0.46.0: static, DamageProbe's weapon names
    {
        how = "no-type";
        Type t = null;
        try { t = GameApi.T(typeName); } catch { }
        if (t == null) return null;

        how = "no-method";
        const BindingFlags stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                  BindingFlags.FlattenHierarchy;
        for (Type bt = t; bt != null; bt = bt.BaseType)
        {
            try
            {
                var p = bt.GetProperty("instance", stat) ?? bt.GetProperty("Instance", stat);
                if (p != null)
                {
                    var v = p.GetValue(null);
                    if (v != null) { how = "prop"; return v; }
                }
            }
            catch { }
            try
            {
                var f = bt.GetField("s_instance", stat) ?? bt.GetField("sInstance", stat);
                if (f != null)
                {
                    var v = f.GetValue(null);
                    if (v != null) { how = "field"; return v; }
                }
            }
            catch { }
        }
        try
        {
            var legacy = GameApi.GetStatic(typeName, "instance");
            if (legacy != null) { how = "gameapi"; return legacy; }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// v0.25.0 r2: one <c>ESP_NAME_API</c> line per STATE CHANGE (dedup by text) and at most
    /// <see cref="NameApiMax"/> lines per session, so a live session shows exactly where the chain bound or
    /// broke without one line per item: <c>bound level=.. table=.. sid=.. name=..</c> or
    /// <c>unavailable tried=N reason=no-type|no-method|no-name</c>.
    /// </summary>
    private void NameApi(string detail)
    {
        if (detail == _nameApiState) return;
        _nameApiState = detail;
        if (_nameApiLines >= NameApiMax) return;
        _nameApiLines++;
        Plugin.Heartbeat("ESP_NAME_API", detail);
    }

    /// <summary>v0.25.0: the <c>Name</c> of an itemdataclass/relicdataclass proxy, trimmed; null when absent.</summary>
    internal static string DataName(object dataclass)
    {
        if (dataclass == null) return null;
        try
        {
            string s = GameApi.GetInst(dataclass, "Name") as string;
            if (string.IsNullOrEmpty(s)) s = GameApi.GetInst(dataclass, "name") as string;
            if (string.IsNullOrEmpty(s)) return null;
            s = s.Trim();
            return s.Length == 0 ? null : s;
        }
        catch { return null; }
    }

    /// <summary>v0.25.0: one throttled <c>ESP_NAME_MISS</c> line per 5 s, at most 20 per session.</summary>
    private void NameMiss(int sid, int ft, int shape, int tried)
    {
        if (_dropNameMissLines >= 20) return;
        float now = Time.realtimeSinceStartup;
        if (now < _dropNameMissNext) return;
        _dropNameMissNext = now + 5f;
        _dropNameMissLines++;
        Plugin.Heartbeat("ESP_NAME_MISS", "id=" + sid + " ft=" + ft + " shape=" + shape + " tried=" + tried);
    }

    /// <summary>
    /// v0.25.0: elide a label to <paramref name="max"/> characters (a trailing '…' marks the cut). Surrogate
    /// pairs are never split, so a name is either kept whole or cut at a real character boundary.
    /// </summary>
    private static string TruncLabel(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 1 || s.Length <= max) return s;
        int n = 0, cut = -1;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLowSurrogate(s[i])) continue;
            if (n == max) { cut = i; break; }
            n++;
        }
        if (cut < 0) return s;
        return s.Substring(0, cut).TrimEnd() + "…";
    }

    // ============================================================================================
    // v0.30.0: render-time text cleanup, per-entity cache, off-screen prefilter, per-frame cost.
    // ============================================================================================

    /// <summary>
    /// v0.30.0: strip the game's localization tag prefix (<c>#NT#</c>, <c>#XX#</c>) from a FINAL display
    /// string. The game's own UI does this before showing text; the ESP must too, otherwise a drop reads
    /// <c>#NT#普通妖气掉落物</c>. RENDER ONLY - cache keys keep the raw dataclass string, so nothing that
    /// keys on a name changes. Repeated prefixes are stripped (up to <see cref="TagStripPasses"/>).
    /// </summary>
    private static string RenderText(string s)
    {
        if (string.IsNullOrEmpty(s) || s[0] != '#') return s;
        try
        {
            for (int i = 0; i < TagStripPasses; i++)
            {
                var m = TagPrefix.Match(s);
                if (!m.Success || m.Length >= s.Length) break;
                s = s.Substring(m.Length);
            }
            return s;
        }
        catch { return s; }
    }

    /// <summary>
    /// v0.30.0: the per-entity cache row, refreshed when the ObjectID is new, the (sid, shape) pair changed or
    /// the level changed. Every reflection-backed fact the ESP needs (classification, chest component, interact
    /// state) is stored here, so the frame path is dictionary lookups only.
    /// </summary>
    private EntCache Ent(int id, NewPlayerObject o)
    {
        if (_entEpoch != Plugin.LevelEpoch)
        {
            _entEpoch = Plugin.LevelEpoch;
            _ent.Clear();
        }
        int sid = 0, shape = 0, ft = 0;
        try { sid = o.SID; shape = o.Shape; ft = (int)o.FightType; } catch { }
        if (id != 0 && _ent.TryGetValue(id, out var e) && e.Sid == sid && e.Shape == shape) return e;
        e = new EntCache { Sid = sid, Shape = shape, Ft = ft };
        if (id != 0)
        {
            if (_ent.Count >= EntCacheMax) _ent.Clear();
            _ent[id] = e;
        }
        return e;
    }

    /// <summary>
    /// v0.30.0: fill the reflection-backed facts ONCE per entity. The chest-component verdict is a TryCast chain
    /// over the box NPCs (<c>OCNpc.OCItemBoxNpc</c> api-27663057:2637, <c>OCLockedBoxNpc</c> 1160581,
    /// <c>OCMagicBoxNpc</c> 1160602, <c>OCRoomChallegeBoxNpc</c> 1160874 - all reachable through
    /// <c>NewPlayerObject.NPCOPCom</c> api-27663057:2087), and the interact state is the same
    /// <see cref="ReadChest"/> route the opened-chest filter uses.
    /// </summary>
    private void Probe(NewPlayerObject o, EntCache e)
    {
        if (e.Probed) return;
        e.Probed = true;
        e.St = new ChestState { InteractStatus = -1, InteractType = -1, IsAniOpen = -1, PropInteract = -1 };
        try
        {
            var npc = GameApi.GetInst(o, "NPCOPCom");
            if (npc is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b)
            {
                if (b.TryCast<OCNpc.OCItemBoxNpc>() != null ||
                    b.TryCast<OCNpc.OCLockedBoxNpc>() != null ||
                    b.TryCast<OCNpc.OCMagicBoxNpc>() != null ||
                    b.TryCast<OCNpc.OCRoomChallegeBoxNpc>() != null)
                    e.ChestCom = true;
            }
        }
        catch { }
        try { e.St = ReadChest(o); } catch { }
    }

    /// <summary>v0.30.0: is this entity one of the box NPCs (= a chest)? Cached per ObjectID.</summary>
    private bool IsChestCom(NewPlayerObject o, int id)
    {
        var e = Ent(id, o);
        if (!e.Probed) Probe(o, e);
        return e.ChestCom;
    }

    /// <summary>v0.30.0: chest-component test for the drop-label gate (no id -> an uncached one-off probe).</summary>
    private bool HasChestCom(NewPlayerObject o)
    {
        int id = 0;
        try { id = o.ObjectID; } catch { }
        if (id != 0) return IsChestCom(o, id);
        var tmp = new EntCache();
        Probe(o, tmp);
        return tmp.ChestCom;
    }

    /// <summary>
    /// v0.30.0: cheap "would the ESP draw this at all" prefilter - anchor exists, within EspMaxDistance and in
    /// front of the camera. Runs BEFORE the chest/NPC gates and before any naming, so an off-screen entity costs
    /// two vector ops and no reflection. FAIL-OPEN (true) on a read error: never hide something by accident.
    /// </summary>
    private static bool Visible(NewPlayerObject o, Camera cam)
    {
        try
        {
            if (cam == null) return false;
            var anchor = o.centerPointTrans != null ? o.centerPointTrans : o.gameTrans;
            if (anchor == null) return false;
            Vector3 p = anchor.position;
            Vector3 eye = cam.transform.position;
            float dx = p.x - eye.x, dy = p.y - eye.y, dz = p.z - eye.z;
            float max = Settings.EspMaxDistance.Value;
            if (dx * dx + dy * dy + dz * dz > max * max) return false;
            Vector3 s = cam.WorldToScreenPoint(p);
            if (s.z <= 0f) return false;
            return s.x >= -64f && s.x <= Screen.width + 64f && s.y >= -64f && s.y <= Screen.height + 64f;
        }
        catch { return true; }
    }

    /// <summary>v0.30.0: ESP_COST, 1 s throttle - the evidence line for "is the ESP the frame-time culprit".</summary>
    private void CostLog(System.Diagnostics.Stopwatch sw, int n)
    {
        try
        {
            sw.Stop();
            float now = Time.realtimeSinceStartup;
            if (now < _costNext) return;
            _costNext = now + 1f;
            Plugin.Heartbeat("ESP_COST", "ms=" + sw.Elapsed.TotalMilliseconds.ToString("F2") +
                " n=" + n + " named=" + _namedThisFrame);
        }
        catch { }
    }
}
