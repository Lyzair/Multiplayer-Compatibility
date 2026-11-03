using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>Persona Weapons Unbound by shunter</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3766728761"/>
    /// <see href="https://github.com/sam-hunt/PersonaWeaponsUnbound"/>
    // The customize job (JobDriver_CustomizeWeapon) opens Dialog_WeaponCustomization from a toil
    // initAction, so the dialog opens on every peer. The next toil's tickAction then decided from
    // local UI state: `spec != null` -> next toil, else `!WindowStack.IsOpen<Dialog>()` -> end the
    // job. spec was written by the dialog's CommitCustomization (ingredient reservation +
    // driver.SetSpec) on the confirming peer only, and cancel/close ended the job on the closing
    // peer only. forcePause does not stop ticks in MP, so job progress, the weapon conversion and
    // the bond severing diverged per peer.
    //
    // - Confirm: CommitCustomization is replaced in the interface. The dialog still builds the spec
    //   locally (name auto-generation, BuildCustomizationSpec - pure dialog state, local Rand is fine
    //   there), then calls driver.SetSpec(spec), which is a synced method with the spec exposed
    //   (CustomizationSpec is IExposable). The driver is synced as its pawn plus the job's loadID, so
    //   a command for a job that already ended resolves to null and is dropped. In the synced call a
    //   prefix runs the ingredient reservation (IngredientReservation.TryReserveIngredientsForJob,
    //   map-deterministic) on every peer; on failure the spec is not set and the issuer's dialog shows
    //   the mod's own failure message and stays open, as in single player. On success every peer's
    //   copy of the dialog for that pawn is closed.
    // - Cancel: any close of the dialog from the interface (Cancel, close X, Escape, the render-error
    //   handler) sends a synced cancel that ends the job on every peer, unless a spec was already set.
    //   Closes during a synced command (the commit/cancel closing the other copies) or during the
    //   simulation (a second pawn's dialog replacing the first, onlyOneOfTypeAllowed) send nothing.
    // - Tick: in MP the wait toil only checks spec; the WindowStack.IsOpen check is skipped, so the
    //   job waits until a synced commit or cancel arrives (or the pawn is given another order).
    // - Other peers: every player sees the dialog (it is opened from the simulation), and either one
    //   may confirm or cancel; the first synced decision wins and closes all copies. A player who
    //   joined or reloaded while the job waits has no copy; the job then waits for another player's
    //   decision or for the pawn to be ordered elsewhere.
    // Already safe: the customize gizmo/float-menu entries end in TryTakeOrderedJob (synced); the
    // dialog's preview Thing is made in the interface (local ids, Rand pushed); Randomize only edits
    // dialog state; the work toils draw no Rand outside the simulation.
    [MpCompatFor("shunter.personaweaponsunbound")]
    public class PersonaWeaponsUnbound
    {
        private static Type driverType;
        private static Type dialogType;
        private static FieldInfo specField;
        private static FieldInfo totalCostField;
        private static AccessTools.FieldRef<object, Pawn> dialogPawnField;
        private static AccessTools.FieldRef<object, string> dialogDesiredNameField;
        private static AccessTools.FieldRef<object, ThingDef> dialogPersonaDefField;
        private static AccessTools.FieldRef<object, IList> dialogDesiredTraitsField;
        private static FastInvokeHandler dialogResultingDefGetter;
        private static FastInvokeHandler dialogGenerateWeaponName;
        private static FastInvokeHandler dialogBuildCustomizationSpec;
        private static FastInvokeHandler dialogHandleReservationFailure;
        private static MethodInfo setSpecMethod;
        private static FastInvokeHandler tryReserveIngredients;
        private static PropertyInfo reservationIsSuccess;
        private static FieldInfo waitTickDriverField;

        public PersonaWeaponsUnbound(ModContentPack mod)
        {
            driverType = AccessTools.TypeByName("PersonaWeaponsUnbound.JobDriver_CustomizeWeapon");
            dialogType = AccessTools.TypeByName("PersonaWeaponsUnbound.Dialog_WeaponCustomization");
            var specType = AccessTools.TypeByName("PersonaWeaponsUnbound.CustomizationSpec");
            var reservationType = AccessTools.TypeByName("PersonaWeaponsUnbound.HaulPlanning.IngredientReservation");
            if (driverType == null || dialogType == null || specType == null || reservationType == null)
            {
                Log.Error("MPCompat :: Persona Weapons Unbound - could not find type, weapon customization will not be synced.");
                return;
            }

            specField = AccessTools.DeclaredField(driverType, "spec");
            totalCostField = AccessTools.DeclaredField(specType, "totalCost");
            dialogPawnField = AccessTools.FieldRefAccess<Pawn>(dialogType, "pawn");
            dialogDesiredNameField = AccessTools.FieldRefAccess<string>(dialogType, "desiredName");
            dialogPersonaDefField = AccessTools.FieldRefAccess<ThingDef>(dialogType, "personaDef");
            dialogDesiredTraitsField = AccessTools.FieldRefAccess<IList>(dialogType, "desiredTraits");
            dialogResultingDefGetter = MethodInvoker.GetHandler(AccessTools.DeclaredPropertyGetter(dialogType, "ResultingDef"));
            dialogGenerateWeaponName = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(dialogType, "GenerateWeaponName"));
            dialogBuildCustomizationSpec = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(dialogType, "BuildCustomizationSpec"));
            dialogHandleReservationFailure = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(dialogType, "HandleReservationFailure"));
            var tryReserve = AccessTools.DeclaredMethod(reservationType, "TryReserveIngredientsForJob");
            tryReserveIngredients = MethodInvoker.GetHandler(tryReserve);
            reservationIsSuccess = AccessTools.DeclaredProperty(tryReserve.ReturnType, "IsSuccess");
            setSpecMethod = AccessTools.DeclaredMethod(driverType, "SetSpec");

            // Confirm: the spec travels exposed; the driver as pawn + job id.
            MP.RegisterSyncWorker<JobDriver>(SyncCustomizeDriver, driverType);
            MP.RegisterSyncMethod(setSpecMethod).ExposeParameter(0);
            MpCompat.harmony.Patch(setSpecMethod,
                prefix: new HarmonyMethod(typeof(PersonaWeaponsUnbound), nameof(PreSetSpec)),
                postfix: new HarmonyMethod(typeof(PersonaWeaponsUnbound), nameof(PostSetSpec)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, "CommitCustomization"),
                prefix: new HarmonyMethod(typeof(PersonaWeaponsUnbound), nameof(PreCommitCustomization)));

            // Cancel: any interface close of the dialog.
            MP.RegisterSyncMethod(typeof(PersonaWeaponsUnbound), nameof(SyncedCancel));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, nameof(Window.PreClose)),
                postfix: new HarmonyMethod(typeof(PersonaWeaponsUnbound), nameof(PostDialogPreClose)));

            // Tick: the wait toil's tickAction, found by its WindowStack.IsOpen<Dialog_WeaponCustomization> call.
            var waitTick = FindWaitForDialogTick();
            if (waitTick == null)
            {
                Log.Error("MPCompat :: Persona Weapons Unbound - could not find the wait-for-dialog tick action, a closed dialog may end the customize job on one peer only.");
                return;
            }
            if (!driverType.IsAssignableFrom(waitTick.DeclaringType))
                waitTickDriverField = AccessTools.GetDeclaredFields(waitTick.DeclaringType)
                    .FirstOrDefault(f => driverType.IsAssignableFrom(f.FieldType));
            MpCompat.harmony.Patch(waitTick,
                prefix: new HarmonyMethod(typeof(PersonaWeaponsUnbound), nameof(PreWaitForDialogTick)));
        }

        private static MethodInfo FindWaitForDialogTick()
        {
            bool CallsIsOpenDialog(MethodInfo method)
            {
                try
                {
                    return PatchProcessor.ReadMethodBody(method).Any(instr =>
                        instr.Value is MethodInfo { Name: nameof(WindowStack.IsOpen), IsGenericMethod: true } called
                        && called.DeclaringType == typeof(WindowStack)
                        && called.GetGenericArguments()[0] == dialogType);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            var candidates = new[] { driverType }.Concat(driverType.GetNestedTypes(AccessTools.all))
                .SelectMany(t => t.GetMethods(AccessTools.allDeclared))
                .Where(m => !m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null)
                .Where(CallsIsOpenDialog)
                .ToList();
            return candidates.Count == 1 ? candidates[0] : null;
        }

        private static object GetSpec(JobDriver driver) => specField.GetValue(driver);

        private static JobDriver CustomizeDriverOf(Pawn pawn)
        {
            var driver = pawn?.jobs?.curDriver;
            return driver != null && driverType.IsInstanceOfType(driver) ? driver : null;
        }

        private static void SyncCustomizeDriver(SyncWorker sync, ref JobDriver driver)
        {
            if (sync.isWriting)
            {
                sync.Write(driver.pawn);
                sync.Write(driver.job?.loadID ?? -1);
            }
            else
            {
                var pawn = sync.Read<Pawn>();
                var jobId = sync.Read<int>();
                var current = CustomizeDriverOf(pawn);
                driver = current != null && current.job != null && current.job.loadID == jobId ? current : null;
            }
        }

        private static IEnumerable<Window> DialogsFor(Pawn pawn) =>
            Find.WindowStack.Windows.Where(w => dialogType.IsInstanceOfType(w) && dialogPawnField(w) == pawn).ToList();

        private static void CloseDialogsFor(Pawn pawn)
        {
            foreach (var window in DialogsFor(pawn))
                window.Close(false);
        }

        // Interface side of the confirm button: build the spec here, commit it through synced SetSpec.
        private static bool PreCommitCustomization(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var driver = CustomizeDriverOf(dialogPawnField(__instance));
            if (driver == null || GetSpec(driver) != null)
            {
                // The job ended (drafted, other order) or another player already confirmed.
                __instance.Close();
                return false;
            }

            // Same name auto-generation the original runs before building the spec.
            if (dialogResultingDefGetter(__instance) == dialogPersonaDefField(__instance)
                && string.IsNullOrEmpty(dialogDesiredNameField(__instance))
                && dialogDesiredTraitsField(__instance).Count > 0
                && dialogGenerateWeaponName(__instance) is string regenerated)
                dialogDesiredNameField(__instance) = regenerated;

            var spec = dialogBuildCustomizationSpec(__instance);
            setSpecMethod.Invoke(driver, new[] { spec });
            return false;
        }

        // Synced SetSpec: reserve the ingredients on every peer before the spec is accepted.
        private static bool PreSetSpec(JobDriver __instance, object s)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;
            if (s == null || GetSpec(__instance) != null)
                return false;

            var result = tryReserveIngredients(null, __instance.pawn, totalCostField.GetValue(s));
            if ((bool)reservationIsSuccess.GetValue(result))
                return true;

            if (MP.IsExecutingSyncCommandIssuedBySelf)
            {
                var dialog = DialogsFor(__instance.pawn).FirstOrDefault();
                if (dialog != null)
                    dialogHandleReservationFailure(dialog, result);
            }
            return false;
        }

        private static void PostSetSpec(JobDriver __instance, object s)
        {
            if (MP.IsInMultiplayer && MP.IsExecutingSyncCommand && s != null && GetSpec(__instance) == s)
                CloseDialogsFor(__instance.pawn);
        }

        private static void PostDialogPreClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface)
                return;

            var pawn = dialogPawnField(__instance);
            var driver = CustomizeDriverOf(pawn);
            if (driver?.job != null && GetSpec(driver) == null)
                SyncedCancel(pawn, driver.job.loadID);
        }

        private static void SyncedCancel(Pawn pawn, int jobId)
        {
            var driver = CustomizeDriverOf(pawn);
            if (driver?.job == null || driver.job.loadID != jobId || GetSpec(driver) != null)
                return;

            CloseDialogsFor(pawn);
            driver.EndJobWith(JobCondition.Incompletable);
        }

        // In MP only the synced spec decides; a closed local window no longer ends the job.
        private static bool PreWaitForDialogTick(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var driver = waitTickDriverField != null
                ? waitTickDriverField.GetValue(__instance) as JobDriver
                : __instance as JobDriver;
            if (driver == null)
                return true;

            if (GetSpec(driver) != null)
                driver.ReadyForNextToil();
            return false;
        }
    }
}
