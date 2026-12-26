using System;
using System.Collections.Generic;
using UnityEngine;
using Cast = SkillBolt.CSkillBase;
using Split = SkillBolt.SplitArrowCartoon;
using Arrow = SkillBolt.SplitArrowCartoon.ArrowData;

namespace GRAssist;

internal static partial class InstantHit
{
    private readonly record struct ArrowWrite(Arrow Arrow, IntPtr Bullet, Vector3 BeforeDir, Vector3 DuringDir,
        float Before, float During, float Dt);

    private static void StartArrows(Split group, Cast skill)
    {
        var list = group.m_ArrowDataList;
        int count = group.m_SplitNum;
        if (list == null || count < 1 || count > 64 || list.Count != count ||
            (int)group.m_targetType != Enemy || group.IsClose || !Positive(group.m_linedistance) ||
            !Ballistics.Finite(group.maxAngle1) || !Ballistics.Finite(group.m_accelerated) ||
            !Ballistics.Finite(group.m_acceleratedSec)) return;
        var first = list[0];
        if (first == null || first.MoveDistance != 0f) return;
        var lockList = group.initalLockList;
        int target = Plugin.AimSolutionNow?.TargetId ?? 0;
        if (target == 0) return;
        if (lockList != null)
        {
            if (lockList.Count > 64) return;
            for (int i = 0; i < lockList.Count; i++)
                if (lockList[i] > 0 && lockList[i] != target) return;
        }
        float now = Time.realtimeSinceStartup;
        var start = group.m_StartPos;
        // All the arrows in this volley have the same launch position. Validate it once.
        var muzzle = skill.MuzzleTran;
        if (!GameApi.Alive(muzzle) || !PlanCore(skill, group.SkillObj, start, muzzle.position, group.m_Distance,
                ShotControl.ProjectileMask, now, group.m_SID, InstantPath.Arrows, out var shot, out _)) return;
        for (int i = 0; i < count; i++)
        {
            var arrow = list[i];
            if (arrow == null || arrow.MoveDistance != 0 || arrow.IsSecondLock || arrow.Pierce <= 0 ||
                (arrow.TargetID > 0 && arrow.TargetID != target) || arrow.FlyState is not (1 or 2) ||
                !SamePoint(arrow.NowPos, start) || !SamePoint(arrow.OldPos, start) ||
                !GameApi.Alive(arrow.Arrow?.m_Bullet) || !Ballistics.Finite(arrow.Forward) ||
                !Step(in shot, arrow.Speed, shot.Distance, group.m_Distance, now, out var plan)) continue;
            Vector3 direction = plan.Check;
            if (arrow.FlyState == 2)
            {
                // ModifiedBulletForward applies this rotation before testing the first segment.
                var axis = arrow.RotateAxis;
                if (!Ballistics.Finite(axis) || axis.sqrMagnitude < 1e-8f) continue;
                direction = Quaternion.AngleAxis(-group.maxAngle1 / 10f, axis) * direction;
                if (!Ballistics.Finite(direction)) continue;
            }
            var change = new ArrowWrite(arrow, GameApi.Ptr(arrow.Arrow), arrow.Forward, direction,
                arrow.Speed, plan.During, Time.deltaTime);
            (_segment.Arrows ??= new List<ArrowWrite>(count)).Add(change);
            arrow.Forward = direction;
            if (change.Before != change.During) arrow.Speed = change.During;
            Applied(in plan, now, Normal, arrow.Pierce, change.Before, "split");
        }
    }

    private static void RestoreArrow(Split group, in ArrowWrite change)
    {
        try
        {
            var arrow = change.Arrow;
            if (GameApi.Ptr(arrow.Arrow) != change.Bullet) return;
            if (arrow.MoveDistance == 0f && SamePoint(arrow.Forward, change.DuringDir))
                arrow.Forward = change.BeforeDir;
            if (change.During == change.Before) return;
            // The original increments speed inside, not after UpdateRay. Keep that increment even
            // when it rounded out of the temporarily much larger float.
            float acc = arrow.MoveDistance >= group.m_linedistance ? group.m_accelerated : group.m_acceleratedSec;
            float increment = arrow.MoveDistance > 0f ? acc * change.Dt : 0f;
            if (arrow.Speed == change.During + increment)
                arrow.Speed = change.Before + increment;
            else if (arrow.Speed == change.During)
                arrow.Speed = change.Before;
        }
        catch (Exception e) { Error(e); }
    }
}
