using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace MeleeAnimRenderFix
{
    [StaticConstructorOnStartup]
    public static class Startup
    {
        static Startup()
        {
            // Patch each class on its own: PatchAll stops at the first failure, so one renamed Melee Animation
            // method would silently drop every patch declared after it.
            var harmony = new Harmony("ifchen0.meleeanimrenderfix");
            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(Startup).Assembly))
            {
                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                }
                catch (Exception e)
                {
                    Log.Warning($"[Melee Animation Render Fix] {type.Name} skipped (Melee Animation changed?): {e.InnerException?.Message ?? e.Message}");
                }
            }
            EventFactoryFix.Apply();
            MenuHideSettings.Inject();
        }
    }

    /// <summary>
    /// AM.Events.EventBase derives from ScriptableObject, but its factory creates events with Activator.CreateInstance,
    /// so Unity warns "must be instantiated using the ScriptableObject.CreateInstance method" every time an animation's
    /// events are loaded. Swaps the factory delegates for ScriptableObject.CreateInstance.
    /// </summary>
    public static class EventFactoryFix
    {
        public static void Apply()
        {
            try
            {
                var allBases = (System.Collections.Generic.Dictionary<string, Func<AM.Events.EventBase>>)
                    AccessTools.Field(typeof(AM.Events.EventBase), "allBases").GetValue(null);
                foreach (Type type in typeof(AM.Events.EventBase).AllSubclassesNonAbstract())
                {
                    var probe = (AM.Events.EventBase)ScriptableObject.CreateInstance(type);
                    string id = probe.EventID;
                    UnityEngine.Object.Destroy(probe);
                    if (allBases.ContainsKey(id))
                        allBases[id] = () => (AM.Events.EventBase)ScriptableObject.CreateInstance(type);
                }
            }
            catch (Exception e)
            {
                Log.Warning($"[Melee Animation Render Fix] Could not replace event factory: {e}");
            }
        }
    }

    /// <summary>
    /// Animations restored from a save already have hasStarted set, yet AnimRenderer.RegisterInt calls OnStart again,
    /// which only logs "Started twice!" and returns. Skips that redundant call quietly.
    /// </summary>
    [HarmonyPatch(typeof(AM.AnimRenderer), nameof(AM.AnimRenderer.OnStart))]
    public static class Patch_AnimRenderer_OnStart
    {
        public static bool Prefix(bool ___hasStarted) => !___hasStarted;
    }

    /// <summary>
    /// Melee Animation's RenderPawnAt prefix reads the cached PreRenderResults.parms without checking that they were filled.
    /// When they are default (pawn == null), PawnRenderTree.ParallelPreDraw throws a NullReferenceException every frame.
    /// This prefix runs first and fills the results the same way vanilla RenderPawnAt does, but only when Melee Animation
    /// is about to draw the pawn itself.
    /// </summary>
    [HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt))]
    public static class Patch_PawnRenderer_RenderPawnAt
    {
        private static readonly Type AmPatchType = AccessTools.TypeByName("AM.Patches.Patch_PawnRenderer_RenderPawnAt");
        private static readonly AccessTools.FieldRef<bool> AllowNext =
            AmPatchType == null ? null : AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(AmPatchType, "AllowNext"));

        private static readonly FieldInfo ResultsField = AccessTools.Field(typeof(PawnRenderer), "results");
        private static readonly Type ResultsType = ResultsField?.FieldType;
        private static readonly FieldInfo ValidField = ResultsType == null ? null : AccessTools.Field(ResultsType, "valid");
        private static readonly FieldInfo ParmsField = ResultsType == null ? null : AccessTools.Field(ResultsType, "parms");
        private static readonly MethodInfo GetPreRenderResults = AccessTools.Method(typeof(PawnRenderer), "ParallelGetPreRenderResults");
        private static readonly MethodInfo GetDrawParms = AccessTools.Method(typeof(PawnRenderer), "GetDrawParms");
        private static readonly PropertyInfo DefaultRenderFlagsNow = AccessTools.Property(typeof(PawnRenderer), "DefaultRenderFlagsNow");

        public static bool Prepare() =>
            AllowNext != null && ValidField != null && ParmsField != null && GetPreRenderResults != null
            && GetDrawParms != null && DefaultRenderFlagsNow != null;

        [HarmonyPriority(Priority.First + 100)]
        public static void Prefix(PawnRenderer __instance, Pawn ___pawn, Vector3 drawLoc, Rot4? rotOverride, bool neverAimWeapon)
        {
            if (!AllowNext())
                return;
            try
            {
                object results = ResultsField.GetValue(__instance);
                if ((bool)ValidField.GetValue(results) && ((PawnDrawParms)ParmsField.GetValue(results)).pawn != null)
                    return;

                __instance.EnsureGraphicsInitialized();
                results = GetPreRenderResults.Invoke(__instance, new object[] { drawLoc, rotOverride, neverAimWeapon, true });

                // Vanilla leaves parms empty for pawns hidden from the player; Melee Animation still draws them.
                if (((PawnDrawParms)ParmsField.GetValue(results)).pawn == null)
                {
                    var flags = (PawnRenderFlags)DefaultRenderFlagsNow.GetValue(__instance) | PawnRenderFlags.Clothes | PawnRenderFlags.Headgear;
                    object parms = GetDrawParms.Invoke(__instance, new object[] { drawLoc, 0f, ___pawn.Rotation, __instance.CurRotDrawMode, flags });
                    ParmsField.SetValue(results, parms);
                    ValidField.SetValue(results, true);
                }
                ResultsField.SetValue(__instance, results);
            }
            catch (Exception e)
            {
                Log.ErrorOnce($"[Melee Animation Render Fix] Failed to prepare render results for {___pawn}: {e}", 0x4D41_5246);
            }
        }
    }

    /// <summary>
    /// Melee Animation's RenderPawnAt prefix calls PawnRenderTree.SetDirty on every draw of an animated pawn, which throws
    /// away the whole render tree and re-resolves every graphic (very costly with Humanoid Alien Races) several times per
    /// frame. The rebuild is only needed for a standalone severed head, which must be set up while HasHead is forced on.
    /// For everything else ParallelPreDraw already rebuilds its draw requests whenever flags, skip flags or facing change.
    /// </summary>
    [HarmonyPatch(typeof(AM.Patches.Patch_PawnRenderer_RenderPawnAt), nameof(AM.Patches.Patch_PawnRenderer_RenderPawnAt.Prefix))]
    public static class Patch_AmRenderPawnAt_SetDirty
    {
        private static readonly MethodInfo SetDirty = AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.SetDirty));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(SetDirty))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(Patch_AmRenderPawnAt_SetDirty), nameof(SetDirtyIfNeeded));
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced != 1)
                Log.Warning($"[Melee Animation Render Fix] Expected one SetDirty call in Melee Animation's RenderPawnAt prefix, found {replaced}.");
        }

        public static void SetDirtyIfNeeded(PawnRenderTree tree)
        {
            if (AM.Patches.Patch_PawnRenderer_RenderPawnAt.NextDrawMode == AM.Patches.Patch_PawnRenderer_RenderPawnAt.DrawMode.HeadStandalone)
                tree.SetDirty();
        }
    }

    /// <summary>
    /// PatchMaster.GetAnimator caches the last (pawn, renderer) pair in shared static fields and reads them back outside
    /// its lock. Vanilla calls it from the parallel pre-draw jobs (via IsPsychologicallyInvisible), so one thread can
    /// return another pawn's animator. That pawn is then pre-rendered as invisible for a frame: no shadow and drawn with
    /// the invisibility shader. Replaces it with the plain dictionary lookup, which is read-only during those jobs.
    /// </summary>
    [HarmonyPatch("AM.Patches.PatchMaster", "GetAnimator")]
    public static class Patch_PatchMaster_GetAnimator
    {
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(Pawn pawn, ref AM.AnimRenderer __result)
        {
            __result = AM.AnimRenderer.TryGetAnimator(pawn);
            return false;
        }
    }

    /// <summary>
    /// SweepMesh.Rebuild assigns vertices before indices without clearing the mesh. When an animation's time jumps back
    /// (e.g. a looping duel), PartWithSweep rebuilds the trail with fewer vertices than the old index buffer references,
    /// so Unity rejects the vertices ("Mesh.vertices is too small") and then the colors ("Mesh.colors is out of bounds").
    /// Clears the mesh first so the new arrays are always accepted.
    ///
    /// The trail is built with MeshTopology.Quads. RimWorld 1.7's engine (Waylith) reads any non-triangle index list as
    /// triangles, so the quads come out misaligned and only fragments of the trail are drawn. There each quad is split
    /// into two triangles here, which is what Unity itself does internally before handing quads to the GPU.
    /// Melee Animation builds for 1.7 already emit triangles (SweepMesh.AddQuadIndices), so the split is skipped there.
    /// </summary>
    [HarmonyPatch(typeof(AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>), nameof(AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>.Rebuild))]
    public static class Patch_SweepMesh_Rebuild
    {
        private static readonly bool QuadsUnsupported = DetectQuadsUnsupported();

        private static readonly AccessTools.FieldRef<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<Vector3>> Vertices =
            AccessTools.FieldRefAccess<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<Vector3>>("vertices");
        private static readonly AccessTools.FieldRef<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<Color>> Colors =
            AccessTools.FieldRefAccess<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<Color>>("colors");
        private static readonly AccessTools.FieldRef<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<ushort>> Indices =
            AccessTools.FieldRefAccess<AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>, List<ushort>>("indices");

        // Reused between calls; trails are only rebuilt on the main thread.
        private static readonly List<int> triangles = new List<int>(384);

        public static bool Prefix(AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data> __instance)
        {
            Mesh mesh = __instance.Mesh;
            mesh.Clear();
            if (!QuadsUnsupported)
                return true;

            List<ushort> quads = Indices(__instance);
            triangles.Clear();
            for (int i = 0; i + 3 < quads.Count; i += 4)
            {
                int a = quads[i], b = quads[i + 1], c = quads[i + 2], d = quads[i + 3];
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                triangles.Add(a); triangles.Add(c); triangles.Add(d);
            }
            mesh.SetVertices(Vertices(__instance));
            mesh.SetIndices(triangles, MeshTopology.Triangles, 0);
            mesh.SetColors(Colors(__instance));
            mesh.RecalculateNormals();
            return false;
        }

        private static bool DetectQuadsUnsupported()
        {
            // Newer Melee Animation builds already write triangle indices; splitting them again would scramble the trail.
            if (AccessTools.Method(typeof(AM.Sweep.SweepMesh<AM.Sweep.PartWithSweep.Data>), "AddQuadIndices") != null)
                return false;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name == "Waylith")
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// With Simple Sidearms, GetFirstMeleeWeapon can return a melee sidearm from the inventory while a ranged weapon is
    /// equipped. OutcomeUtility.Damage then retries TryGetMeleeVerb 1000 times looking for a verb from that sidearm,
    /// which can never be offered because only the primary weapon provides verbs, logs "Failed to find random verb"
    /// and skips the damage. Uses the primary weapon (or bare hands) for the damage instead.
    /// </summary>
    [HarmonyPatch(typeof(AM.Outcome.OutcomeUtility), "Damage")]
    public static class Patch_OutcomeUtility_Damage
    {
        public static void Prefix(Pawn attacker, ref AM.Outcome.OutcomeUtility.AdditionalArgs args)
        {
            ThingWithComps primary = attacker?.equipment?.Primary;
            if (args.Weapon != null && args.Weapon != primary)
                args.Weapon = primary;
        }
    }

    /// <summary>
    /// Melee Animation logs two routine combat outcomes through Core.Error, which opens the log window in dev mode:
    /// "has bad job" when another system ends a pawn's job mid-animation (the animation is just cancelled), and
    /// "Accidentally killed or downed" when difficulty or hediffs make an injuring hit lethal. Logs those as warnings;
    /// every other Melee Animation error is left as is.
    /// </summary>
    [HarmonyPatch(typeof(AM.Core), nameof(AM.Core.Error))]
    public static class Patch_Core_Error
    {
        public static bool Prefix(string msg, Exception e)
        {
            if (e != null || msg == null)
                return true;
            if (!msg.Contains(" has bad job: ") && !msg.StartsWith("Accidentally killed or downed "))
                return true;
            AM.Core.Warn(msg);
            return false;
        }
    }

    /// <summary>
    /// MapPawnProcessor picks targets for automatic lassos and executions from the hostile targets cache without
    /// checking invisibility, so pawns lasso enemies they cannot perceive: psychically invisible pawns and hidden
    /// Anomaly entities such as revenants. Both use HediffComp_Invisibility, which vanilla targeting respects through
    /// IsPsychologicallyInvisible. Also drops sleeping targets (dormant mechanoids and pawns asleep in a job), which
    /// otherwise get pulled over and then quietly walk back to their spot. Manual orders are left alone.
    /// </summary>
    [HarmonyPatch("AM.Processing.MapPawnProcessor", "TargetFilter")]
    public static class Patch_MapPawnProcessor_TargetFilter
    {
        public static void Postfix(IAttackTarget target, ref bool __result)
        {
            if (__result && target.Thing is Pawn pawn && (pawn.IsPsychologicallyInvisible() || IsSleeping(pawn)))
                __result = false;
        }

        private static bool IsSleeping(Pawn pawn)
        {
            CompCanBeDormant dormant = pawn.GetComp<CompCanBeDormant>();
            if (dormant != null && !dormant.Awake)
                return true;
            return pawn.jobs?.curDriver?.asleep == true;
        }
    }

    /// <summary>
    /// The lasso line-of-sight validator is meant to block a pull over any building whose fill exceeds the "Max Building
    /// Fill For Lasso Drag" setting, but it also lets through every cell that is walkable. Sandbags and barricades are
    /// walkable, so they never blocked a lasso whatever the setting was; only impassable partial buildings did. The
    /// walkable bypass is dropped so the setting works as described: fill above the setting blocks, open doors pass.
    /// </summary>
    [HarmonyPatch(typeof(AM.Controller.ActionController), "CheckCell")]
    public static class Patch_ActionController_CheckCell
    {
        public static bool Prefix(IntVec3 cell, Map map, ref bool __result)
        {
            Building edifice = cell.GetEdifice(map);
            __result = edifice == null
                || edifice.def.fillPercent <= AM.Core.Settings.MaxFillPctForLasso
                || (edifice is Building_Door door && door.Open);
            return false;
        }
    }

    /// <summary>
    /// Melee Animation passes its cover validator (CheckCell above) to GenSight.LineOfSightToThing, but vanilla drops the
    /// validator for 1x1 things, which covers nearly every pawn. So the cover setting only ever affected the range ring,
    /// never the actual lasso check. These calls are redirected to a version that keeps the validator.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Grapple_LineOfSightToThing
    {
        private static readonly MethodInfo LineOfSightToThing = AccessTools.Method(typeof(GenSight), nameof(GenSight.LineOfSightToThing));

        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AM.Controller.ActionController), nameof(AM.Controller.ActionController.GetGrappleReport));
            yield return AccessTools.Method(typeof(AM.Grappling.JobDriver_GrapplePawn), "TickPreEnsnare");
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(LineOfSightToThing))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(Patch_Grapple_LineOfSightToThing), nameof(LineOfSightToThingWithValidator));
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced == 0)
                Log.Warning($"[Melee Animation Render Fix] No LineOfSightToThing call found in {__originalMethod.DeclaringType.Name}.{__originalMethod.Name}; lasso cover check not applied there.");
        }

        public static bool LineOfSightToThingWithValidator(IntVec3 start, Thing t, Map map, bool skipFirstCell, Func<IntVec3, bool> validator)
        {
            if (t.def.size == IntVec2.One)
                return GenSight.LineOfSight(start, t.Position, map, skipFirstCell, validator);
            return GenSight.LineOfSightToThing(start, t, map, skipFirstCell, validator);
        }
    }

    /// <summary>
    /// Automatic friendly duels pick a partner without checking whether it is busy with a ritual, gathering or other
    /// group activity, and start the duel job on it directly. A psychic ritual invoker pulled away drops its offering
    /// and the ritual fails. Pawns that belong to a lord are no longer considered for automatic duels.
    /// </summary>
    [HarmonyPatch(typeof(AM.AutoDuel.AutoFriendlyDuelMapComp), nameof(AM.AutoDuel.AutoFriendlyDuelMapComp.CanPawnDuel))]
    public static class Patch_AutoFriendlyDuelMapComp_CanPawnDuel
    {
        public static void Postfix(Pawn pawn, ref bool __result)
        {
            if (__result && pawn.GetLord() != null)
                __result = false;
        }
    }

    /// <summary>
    /// Hovering an execution or lasso option in the drafted float menu (for disabled ones, the "?" cooldown icon) draws
    /// the lasso range ring every frame, running a line-of-sight check for each of up to about 1,800 cells in range.
    /// Same ring and tooltip, but the visible cells are cached as offsets from the pawn and drawn around its current
    /// position. Line of sight is recomputed at most every 15 frames while the pawn walks, and once a second otherwise
    /// (so opened doors and new walls still show up); a new pawn, map or radius recomputes it immediately.
    /// </summary>
    [HarmonyPatch(typeof(AM.UI.DraftedFloatMenuOptionsUI), "HoverAction")]
    public static class Patch_DraftedFloatMenuOptionsUI_HoverAction
    {
        private const int MovedRefreshFrames = 15;
        private const int RefreshFrames = 60;

        private static readonly List<IntVec3> ringOffsets = new List<IntVec3>();
        private static readonly List<IntVec3> ringCells = new List<IntVec3>();
        private static Pawn cachedPawn;
        private static Map cachedMap;
        private static IntVec3 cachedCenter;
        private static float cachedRadius = -1f;
        private static int cachedFrame = -RefreshFrames;

        private static bool failed;

        public static bool Prefix(Pawn pawn, string tt)
        {
            if (failed)
                return true;
            try
            {
                Hover(pawn, tt);
            }
            catch (Exception e)
            {
                // Melee Animation changed something this replacement relies on; fall back to its own HoverAction.
                failed = true;
                Log.Warning($"[Melee Animation Render Fix] Lasso range ring cache disabled (Melee Animation changed?): {e.Message}");
                return true;
            }
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Hover(Pawn pawn, string tt)
        {
            if (pawn == null || !pawn.Spawned)
                return;

            if (Event.current.type == EventType.Repaint && AM.Extensions.TryGetLasso(pawn) != null)
            {
                float radius = pawn.GetStatValue(AM.AM_DefOf.AM_GrappleRadius);
                if (radius <= GenRadial.MaxRadialPatternRadius)
                {
                    RefreshRing(pawn, radius);
                    IntVec3 center = pawn.Position;
                    AM.Extensions.GetAnimManager(pawn).AddPostDraw(() =>
                    {
                        ringCells.Clear();
                        for (int i = 0; i < ringOffsets.Count; i++)
                            ringCells.Add(center + ringOffsets[i]);
                        GenDraw.DrawFieldEdges(ringCells, Color.yellow);
                    });
                }
            }

            if (tt != null)
            {
                Vector2 mouse = Event.current.mousePosition;
                TooltipHandler.TipRegion(new Rect(mouse.x - 1f, mouse.y - 1f, 3f, 3f), tt);
            }
        }

        private static void RefreshRing(Pawn pawn, float radius)
        {
            Map map = pawn.Map;
            IntVec3 center = pawn.Position;
            int age = Time.frameCount - cachedFrame;
            bool sameTarget = pawn == cachedPawn && map == cachedMap && radius == cachedRadius;
            if (sameTarget && age < (center == cachedCenter ? RefreshFrames : MovedRefreshFrames))
                return;

            cachedPawn = pawn;
            cachedMap = map;
            cachedCenter = center;
            cachedRadius = radius;
            cachedFrame = Time.frameCount;

            ringOffsets.Clear();
            Func<IntVec3, bool> validator = c => AM.Controller.ActionController.LOSValidator(c, map);
            int count = GenRadial.NumCellsInRadius(radius);
            for (int i = 0; i < count; i++)
            {
                IntVec3 offset = GenRadial.RadialPattern[i];
                if (GenSight.LineOfSight(center, center + offset, map, false, validator))
                    ringOffsets.Add(offset);
            }
        }
    }

    /// <summary>
    /// Melee Animation's exported curves hold facing, part visibility, draw layering and flips as stepped keys
    /// (infinite tangents). RimWorld 1.7's engine (Waylith) ships its own AnimationCurve whose Evaluate always does
    /// Hermite interpolation, so every stepped segment comes out as NaN: the facing then reads as 0 (north) and parts
    /// blink or vanish. When the result is not finite, returns what Unity returns for a stepped segment instead: the
    /// value of the left key. Only applies where AnimationCurve is managed code (Waylith); on 1.6 Unity handles it.
    /// </summary>
    [HarmonyPatch(typeof(AnimationCurve), nameof(AnimationCurve.Evaluate))]
    public static class Patch_AnimationCurve_Evaluate
    {
        private static readonly FieldInfo KeysField = AccessTools.Field(typeof(AnimationCurve), "_keys");
        private static readonly AccessTools.FieldRef<AnimationCurve, List<UnityEngine.Keyframe>> Keys =
            KeysField != null && KeysField.FieldType == typeof(List<UnityEngine.Keyframe>)
                ? AccessTools.FieldRefAccess<AnimationCurve, List<UnityEngine.Keyframe>>(KeysField)
                : null;

        public static bool Prepare() => Keys != null;

        public static void Postfix(AnimationCurve __instance, float time, ref float __result)
        {
            if (!float.IsNaN(__result) && !float.IsInfinity(__result))
                return;
            List<UnityEngine.Keyframe> keys = Keys(__instance);
            int last = keys.Count - 2;
            for (int i = 0; i <= last; i++)
            {
                UnityEngine.Keyframe left = keys[i];
                UnityEngine.Keyframe right = keys[i + 1];
                if (time >= right.time && i != last)
                    continue;
                if (float.IsInfinity(left.outTangent) || float.IsInfinity(right.inTangent))
                    __result = left.value;
                return;
            }
        }
    }

    /// <summary>
    /// AnimRenderer.Draw only honours delayedDestroy after drawing the pawns, so one draw exception keeps a finished
    /// animation alive forever. Destroys it anyway and lets the exception through for Melee Animation to log.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_AnimRenderer_Draw
    {
        private static readonly Type AnimRendererType = AccessTools.TypeByName("AM.AnimRenderer");
        private static readonly FieldInfo DelayedDestroy = AnimRendererType == null ? null : AccessTools.Field(AnimRendererType, "delayedDestroy");
        private static readonly MethodInfo Destroy = AnimRendererType == null ? null : AccessTools.Method(AnimRendererType, "Destroy");

        public static bool Prepare() => TargetMethod() != null && DelayedDestroy != null && Destroy != null;

        public static MethodBase TargetMethod() => AnimRendererType == null ? null : AccessTools.Method(AnimRendererType, "Draw");

        public static Exception Finalizer(object __instance, Exception __exception)
        {
            if (__exception != null && (bool)DelayedDestroy.GetValue(__instance))
                Destroy.Invoke(__instance, null);
            return __exception;
        }
    }
}
