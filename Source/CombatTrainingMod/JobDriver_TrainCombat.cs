using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace KriilMod_CD;

public class JobDriver_TrainCombat : JobDriver
{
    private static readonly float trainCombatLearningFactor = .15f;
    private int jobStartTick = -1;
    private ThingWithComps startingEquippedWeapon;
    private ThingWithComps trainingWeapon;

    // True once the weapon swap has been planned. Saved so that when a game is loaded mid-training,
    // MakeNewToils (which runs again on load) reuses the saved weapons instead of re-deciding, and
    // yields the same toil list so the saved toil index still lines up.
    private bool weaponSwapInitialized;
    private bool equipTrainingWeaponToilsAdded;

    private Thing Dummy => job.GetTarget(TargetIndex.A).Thing;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref jobStartTick, "jobStartTick");
        // These weapons are world things owned by the pawn's equipment/inventory or the map,
        // so save them as references; deep-saving would create duplicates on load.
        Scribe_References.Look(ref startingEquippedWeapon, "startingEquippedWeapon");
        Scribe_References.Look(ref trainingWeapon, "trainingWeapon");
        Scribe_Values.Look(ref weaponSwapInitialized, "weaponSwapInitialized");
        Scribe_Values.Look(ref equipTrainingWeaponToilsAdded, "equipTrainingWeaponToilsAdded");
    }

    public override string GetReport()
    {
        return Dummy != null ? job.def.reportString.Replace("TargetA", Dummy.LabelShort) : base.GetReport();
    }

    public override bool TryMakePreToilReservations(bool errorOnFailed)
    {
        return pawn.Reserve(job.GetTarget(TargetIndex.A), job);
    }

    private bool isDummyBreaking()
    {
        return Dummy.HitPoints <= Dummy.MaxHitPoints * 0.5;
    }

    private bool isDummyUsable()
    {
        if (isDummyBreaking())
        {
            return false;
        }

        return !Dummy.Destroyed;
    }

    private bool isJobPossible()
    {
        if (!isDummyUsable())
        {
            return false;
        }

        if (learningSaturated())
        {
            return false;
        }

        if (CombatTrainingController.HasDesignation(TargetThingA, CombatTrainingDefOf.TrainCombatDesignation))
        {
            return true;
        }

        if (pawn.equipment.Primary == null)
        {
            return CombatTrainingController.HasDesignation(TargetThingA,
                CombatTrainingDefOf.TrainCombatDesignationMeleeOnly);
        }

        if (CombatTrainingController.HasDesignation(TargetThingA, CombatTrainingDefOf.TrainCombatDesignationMeleeOnly))
        {
            return pawn.equipment.Primary.def.IsMeleeWeapon;
        }

        return CombatTrainingController.HasDesignation(TargetThingA,
            CombatTrainingDefOf.TrainCombatDesignationRangedOnly) && pawn.equipment.Primary.def.IsRangedWeapon;
    }

    private bool isTimeLimitReached()
    {
        return Find.TickManager.TicksGame > jobStartTick + 5000;
    }

    private bool hasTrainingEnded()
    {
        if (isTimeLimitReached())
        {
            return true;
        }

        return !isJobPossible();
    }

    [DebuggerHidden]
    protected override IEnumerable<Toil> MakeNewToils()
    {
        //fail if you can't do violence
        AddFailCondition(() => pawn.WorkTagIsDisabled(WorkTags.Violent));

        // Runs however the job ends (completed, interrupted, drafted, downed, failed), so the
        // pawn never keeps the training weapon. Idempotent: a no-op after the normal end-of-training toils.
        AddFinishAction(_ => restoreEquipmentOnJobEnd());

        // Make sure our dummy isn't already in use
        this.FailOnSomeonePhysicallyInteracting(TargetIndex.A);

        //fail if dummy is despawned null or forbidden
        this.FailOnDespawnedNullOrForbidden(TargetIndex.A);

        /**** START SWITCH TO TRAINING WEAPON ****/
        //Pick up a training weapon if one is nearby. Remember previous weapon
        if (!weaponSwapInitialized)
        {
            weaponSwapInitialized = true;
            jobStartTick = Find.TickManager.TicksGame;
            startingEquippedWeapon = pawn.equipment.Primary;
            trainingWeapon = null;
            equipTrainingWeaponToilsAdded = false;

            if (startingEquippedWeapon == null ||
                !startingEquippedWeapon.def.IsWithinCategory(CombatTrainingDefOf.TrainingWeapons))
            {
                var candidate = getNearestTrainingWeapon(startingEquippedWeapon);
                //reserve training weapon, goto, and equip
                if (candidate != null && !candidate.IsForbidden(pawn) &&
                    Map.reservationManager.CanReserve(pawn, candidate))
                {
                    trainingWeapon = candidate;
                    equipTrainingWeaponToilsAdded = true;
                    pawn.Reserve(trainingWeapon, job);
                    job.SetTarget(TargetIndex.B, trainingWeapon);

                    //reserve previous weapon and set as target c (unarmed pawns have none)
                    if (startingEquippedWeapon != null &&
                        Map.reservationManager.CanReserve(pawn, startingEquippedWeapon))
                    {
                        pawn.Reserve(startingEquippedWeapon, job);
                        job.SetTarget(TargetIndex.C, startingEquippedWeapon);
                    }
                }
            }
        }

        if (equipTrainingWeaponToilsAdded)
        {
            yield return Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.ClosestTouch)
                .FailOnDespawnedNullOrForbidden(TargetIndex.B);
            yield return createEquipToil(TargetIndex.B);
        }

        var endOfTraining = Toils_General.Label();
        var gotoCastPos = Toils_Combat.GotoCastPosition(TargetIndex.A, TargetIndex.B, true, 0.95f)
            .EndOnDespawnedOrNull(TargetIndex.A);
        var ifTrainingDoneJumpToReequip = Toils_Jump.JumpIf(endOfTraining, hasTrainingEnded);
        var castVerb = Toils_Combat.CastVerb(TargetIndex.A, false)
            .FailOn(() => !GenSight.LineOfSightToThing(pawn.Position, TargetThingA, pawn.Map));
        castVerb.AddFinishAction(learnAttackSkill);
        var trainingRoomImpressivenessMoodBoost =
            Toils_General.Do(tryGainCombatTrainingRoomThought);
        var dropTrainingWeapon = Toils_General.Do(() => tryQueueHaulToStorage(tryDropTrainingWeapon()));
        var reequipSwappedStartingWeapon = Toils_General.Do(() => tryReequipStartingWeaponFromInventory());
        var jobEndedLabel = Toils_General.Label();


        yield return Toils_Combat.TrySetJobToUseAttackVerb(TargetIndex.A);
        yield return gotoCastPos;
        yield return Toils_Jump.JumpIfTargetNotHittable(TargetIndex.A, gotoCastPos);
        yield return trainingRoomImpressivenessMoodBoost;
        yield return ifTrainingDoneJumpToReequip;
        yield return castVerb;
        yield return Toils_Jump.Jump(ifTrainingDoneJumpToReequip);

        yield return endOfTraining;

        if (trainingWeapon != null)
        {
            yield return dropTrainingWeapon;
        }

        yield return Toils_Jump.JumpIf(reequipSwappedStartingWeapon,
            () => startingEquippedWeapon == null || pawn.inventory.Contains(startingEquippedWeapon));
        yield return Toils_Goto.GotoThing(TargetIndex.C, PathEndMode.ClosestTouch)
            .FailOnDespawnedNullOrForbidden(TargetIndex.C);
        yield return createEquipToil(TargetIndex.C);
        yield return Toils_Jump.Jump(jobEndedLabel);

        yield return reequipSwappedStartingWeapon;

        yield return jobEndedLabel;
    }

    /*
     * Finish action: puts the pawn's equipment back the way it was, however the job ended.
     * Must be idempotent. Must not start or queue jobs (the job tracker is mid-transition here).
     */
    private void restoreEquipmentOnJobEnd()
    {
        if (pawn == null || pawn.Destroyed || pawn.equipment == null)
        {
            return;
        }

        devLog($"[Combat Training] finish action for {pawn}: primary={pawn.equipment.Primary.ToStringSafe()}, " +
                    $"trainingWeapon={trainingWeapon.ToStringSafe()}, startingWeapon={startingEquippedWeapon.ToStringSafe()}");

        try
        {
            tryDropTrainingWeapon();
            tryReequipStartingWeaponFromInventory();
        }
        catch (System.Exception e)
        {
            Log.Error($"[Combat Training] failed to restore equipment for {pawn}: {e}");
        }
    }

    /*
     * Drops the equipped weapon only if it is the training weapon this job picked up,
     * never the pawn's own weapon.
     */
    private ThingWithComps tryDropTrainingWeapon()
    {
        var equipment = pawn.equipment;
        var primary = equipment?.Primary;
        if (equipment == null || trainingWeapon == null || primary == null || primary != trainingWeapon ||
            !pawn.Spawned)
        {
            return null;
        }

        devLog($"[Combat Training] dropping training weapon {primary} for {pawn}");
        return equipment.TryDropEquipment(primary, out var dropped, pawn.Position, false) ? dropped : null;
    }

    /*
     * Queues a haul job so the pawn carries the dropped training weapon to the best storage
     * (shelf or stockpile) that accepts it. Only call from a toil, never from a finish action:
     * the queued job starts once this job ends normally. If no storage accepts it, the weapon
     * just stays on the floor.
     */
    private void tryQueueHaulToStorage(Thing dropped)
    {
        // Guests (Hospitality) haul too: vanilla only offers them storage they may use (e.g. stockpiles, not
        // shelves), which still gets the weapon off the floor; colonists move it to better storage later.
        if (dropped == null || !dropped.Spawned || pawn.Downed || pawn.Drafted ||
            pawn.WorkTagIsDisabled(WorkTags.Hauling))
        {
            return;
        }

        if (!HaulAIUtility.PawnCanAutomaticallyHaulFast(pawn, dropped, false))
        {
            return;
        }

        var haulJob = HaulAIUtility.HaulToStorageJob(pawn, dropped, false);
        if (haulJob == null)
        {
            return;
        }

        devLog($"[Combat Training] queueing haul of {dropped} to storage for {pawn}");
        pawn.jobs.jobQueue.EnqueueFirst(haulJob, JobTag.Misc);
    }

    private void tryReequipStartingWeaponFromInventory()
    {
        if (startingEquippedWeapon == null || pawn.equipment == null || pawn.equipment.Primary != null ||
            pawn.inventory?.innerContainer == null || !pawn.inventory.innerContainer.Contains(startingEquippedWeapon))
        {
            return;
        }

        devLog($"[Combat Training] re-equipping {startingEquippedWeapon} for {pawn}");
        pawn.inventory.innerContainer.Remove(startingEquippedWeapon);
        pawn.equipment.AddEquipment(startingEquippedWeapon);
    }

    private static void devLog(string message)
    {
        if (Prefs.DevMode)
        {
            Log.Message(message);
        }
    }

    /*
     * Calculates the xp gained. seems like shooting was based off 170f and melee of 200f. Just used 200f for consistency
     */
    private static float CalculateXp(Verb verb, Pawn incomingPawn)
    {
        return trainCombatLearningFactor * 200f * verb.verbProps.AdjustedFullCycleTime(verb, incomingPawn);
    }

    /*
     * Causes pawn to get impressive combat training room mood buff
     */
    private void tryGainCombatTrainingRoomThought()
    {
        var room = pawn.GetRoom();
        if (room == null)
        {
            return;
        }

        //get the impressive stage index for the current room
        var scoreStageIndex =
            RoomStatDefOf.Impressiveness.GetScoreStageIndex(room.GetStat(RoomStatDefOf.Impressiveness));
        //if the stage index exists in the definition (in xml), gain the memory (and buff)
        if (CombatTrainingDefOf.TrainedInImpressiveCombatTrainingRoom.stages[scoreStageIndex] != null)
        {
            pawn.needs.mood.thoughts.memories.TryGainMemory(
                ThoughtMaker.MakeThought(CombatTrainingDefOf.TrainedInImpressiveCombatTrainingRoom,
                    scoreStageIndex));
        }
    }

    private bool learningSaturated()
    {
        var saturated = false;

        var skill = pawn.skills.GetSkill(pawn.equipment?.Primary?.def?.IsRangedWeapon == true
            ? SkillDefOf.Shooting
            : SkillDefOf.Melee);

        if (skill.LearningSaturatedToday ||
            skill.Level == 20 && skill.xpSinceLastLevel >= skill.XpRequiredForLevelUp - 1)
        {
            saturated = true;
        }

        return saturated;
    }

    /*
     * Causes pawn to learn a combat skill based on the verb of the current job.
     */
    private void learnAttackSkill()
    {
        var verbToUse = pawn.jobs.curJob.verbToUse;

        var xpGained = CalculateXp(verbToUse, pawn);
        try
        {
            if (verbToUse.verbProps.IsMeleeAttack)
            {
                pawn.skills.Learn(SkillDefOf.Melee, xpGained);
                CombatTrainingTracker.TrackPawnMeleeSkill(pawn, pawn.skills.GetSkill(SkillDefOf.Melee));
            }
            else
            {
                pawn.skills.Learn(SkillDefOf.Shooting, xpGained);
                CombatTrainingTracker.TrackPawnShootingSkill(pawn, pawn.skills.GetSkill(SkillDefOf.Shooting));
            }
        }
        catch
        {
            // Cannot learn anymore
        }
    }


    private ThingWithComps getNearestTrainingWeaponOfType(ThingDef weaponType)
    {
        var req = ThingRequest.ForDef(weaponType);
        return (ThingWithComps)GenClosest.RegionwiseBFSWorker(TargetA.Thing.Position, pawn.Map, req,
            PathEndMode.OnCell, TraverseParms.For(pawn), x => pawn.CanReserve(x), null, 0, 12, 50f,
            out _, RegionType.Set_Passable, true);
    }

    private ThingWithComps getNearestTrainingWeaponMelee()
    {
        return getNearestTrainingWeaponOfType(CombatTrainingDefOf.MeleeWeapon_TrainingKnife);
    }

    private ThingWithComps getNearestTrainingWeaponRanged()
    {
        ThingWithComps thingWithComps = null;
        ThingDef weaponType;
        if (!pawn.Faction.def.techLevel.IsNeolithicOrWorse())
        {
            weaponType = CombatTrainingDefOf.Gun_TrainingBBGun;
            thingWithComps = getNearestTrainingWeaponOfType(weaponType);
        }

        if (thingWithComps != null)
        {
            return thingWithComps;
        }

        weaponType = CombatTrainingDefOf.Bow_TrainingShort;
        thingWithComps = getNearestTrainingWeaponOfType(weaponType);

        return thingWithComps;
    }

    /*
     * Returns the nearest training weapon.  Enforces training weapons of the same type (melee or ranged) of the
     * weapon passed in, unless the pawn is unarmed.
     */
    private ThingWithComps getNearestTrainingWeapon(Thing currentWeapon)
    {
        ThingWithComps nearestTrainingWeapon = null;

        // If the pawn has a melee weapon, look for a training knife.
        if (currentWeapon != null && currentWeapon.def.IsMeleeWeapon)
        {
            nearestTrainingWeapon = getNearestTrainingWeaponMelee();
        }

        // If the pawn has a ranged weapon, look for a training ranged weapon.
        if (currentWeapon != null && !currentWeapon.def.IsMeleeWeapon)
        {
            nearestTrainingWeapon = getNearestTrainingWeaponRanged();
        }

        // If the pawn does not have a weapon, and the dummy is restricted, look for the appropriate weapon type.
        if (currentWeapon == null &&
            !CombatTrainingController.HasDesignation(TargetThingA, CombatTrainingDefOf.TrainCombatDesignation))
        {
            if (CombatTrainingController.HasDesignation(TargetThingA,
                    CombatTrainingDefOf.TrainCombatDesignationMeleeOnly))
            {
                nearestTrainingWeapon = getNearestTrainingWeaponMelee();
            }
            else if (CombatTrainingController.HasDesignation(TargetThingA,
                         CombatTrainingDefOf.TrainCombatDesignationRangedOnly))
            {
                nearestTrainingWeapon = getNearestTrainingWeaponRanged();
            }
        }

        // If the pawn does not have a weapon, and the dummy is not restricted, look for the closest training weapon of any kind.
        if (currentWeapon != null ||
            !CombatTrainingController.HasDesignation(TargetThingA, CombatTrainingDefOf.TrainCombatDesignation))
        {
            return nearestTrainingWeapon;
        }

        var request = ThingRequest.ForGroup(ThingRequestGroup.Weapon);
        nearestTrainingWeapon = (ThingWithComps)GenClosest.RegionwiseBFSWorker(TargetA.Thing.Position,
            pawn.Map, request, PathEndMode.OnCell,
            TraverseParms.For(pawn),
            x => CombatTrainingDefOf.TrainingWeapons.DescendantThingDefs.Contains(x.def) &&
                 pawn.CanReserve(x), null, 0, 12, 50f, out _,
            RegionType.Set_Passable, true);

        return nearestTrainingWeapon;
    }

    /*
     * Returns a toil that equips the target index weapon
     */
    private Toil createEquipToil(TargetIndex index)
    {
        var equipment = pawn.jobs.curJob.GetTarget(index);
        var toil = new Toil
        {
            initAction = delegate
            {
                var weaponPile = (ThingWithComps)(Thing)equipment;
                ThingWithComps weapon;
                if (weaponPile.def.stackLimit > 1 && weaponPile.stackCount > 1)
                {
                    weapon = (ThingWithComps)weaponPile.SplitOff(1);
                }
                else
                {
                    weapon = weaponPile;
                    weapon.DeSpawn();
                }

                if (pawn.equipment.Primary != null)
                {
                    pawn.equipment.TryTransferEquipmentToContainer(pawn.equipment.Primary,
                        pawn.inventory.innerContainer);
                }

                pawn.equipment.AddEquipment(weapon);

                // SplitOff can hand back a different instance than the job target; track what's actually held.
                if (index == TargetIndex.B)
                {
                    trainingWeapon = weapon;
                }
            },
            defaultCompleteMode = ToilCompleteMode.Instant
        };
        toil.FailOnDespawnedNullOrForbidden(index);
        return toil;
    }

}
