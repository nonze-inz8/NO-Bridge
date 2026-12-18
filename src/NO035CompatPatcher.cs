using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace NO035Compat
{
    public static class Patcher
    {
        public static IEnumerable<string> TargetDLLs { get; } = new[] { "Assembly-CSharp.dll", "UnityEngine.PhysicsModule.dll" };

        static void EmitDefaultReturn(MethodDefinition m, TypeReference retType)
        {
            m.Body = new MethodBody(m);
            m.Body.InitLocals = true;
            var v = new VariableDefinition(retType);
            m.Body.Variables.Add(v);
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldloca_S, v);
            il.Emit(OpCodes.Initobj, retType);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ret);
        }

        static MethodDefinition MakeNoOpMethod(string name, MethodAttributes attrs, TypeReference retVoid, params (string pName, TypeReference pType)[] parameters)
        {
            var m = new MethodDefinition(name, attrs, retVoid);
            foreach (var p in parameters)
                m.Parameters.Add(new ParameterDefinition(p.pName, ParameterAttributes.None, p.pType));
            m.Body = new MethodBody(m);
            m.Body.GetILProcessor().Emit(OpCodes.Ret);
            return m;
        }

        static TypeDefinition EnsureNestedClass(TypeDefinition parent, string name, ModuleDefinition mod)
        {
            var existing = parent.NestedTypes.FirstOrDefault(t => t.Name == name);
            if (existing != null) return existing;

            var nt = new TypeDefinition("", name,
                TypeAttributes.NestedPublic | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
                mod.TypeSystem.Object);
            var objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes));
            var ctor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                mod.TypeSystem.Void);
            ctor.Body = new MethodBody(ctor);
            var il = ctor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, objCtor);
            il.Emit(OpCodes.Ret);
            nt.Methods.Add(ctor);
            parent.NestedTypes.Add(nt);
            return nt;
        }

        public static void Patch(AssemblyDefinition assembly)
        {
            var mod = assembly.MainModule;
            var preExisting = new HashSet<MethodDefinition>();
            foreach (var t in mod.GetAllTypes())
                foreach (var m in t.Methods)
                    preExisting.Add(m);

            if (assembly.Name.Name == "UnityEngine.PhysicsModule")
                PatchPhysicsModule(mod);
            else
                PatchAssemblyCSharp(mod);

            TagCollidingShims(mod, preExisting);
        }

        static void TagCollidingShims(ModuleDefinition mod, HashSet<MethodDefinition> preExisting)
        {
            var obsCtor = mod.ImportReference(typeof(ObsoleteAttribute).GetConstructor(new[] { typeof(string) }));
            if (obsCtor == null) return;

            foreach (var t in mod.GetAllTypes())
            {
                HashSet<string> existingNames = null;
                foreach (var m in t.Methods)
                {
                    if (!preExisting.Contains(m)) continue;
                    if (existingNames == null) existingNames = new HashSet<string>(StringComparer.Ordinal);
                    existingNames.Add(m.Name);
                }
                if (existingNames == null) continue;

                foreach (var m in t.Methods)
                {
                    if (preExisting.Contains(m) || !existingNames.Contains(m.Name)) continue;
                    var attr = new CustomAttribute(obsCtor);
                    attr.ConstructorArguments.Add(new CustomAttributeArgument(mod.TypeSystem.String, "NO035CompatShim"));
                    m.CustomAttributes.Add(attr);
                }
            }
        }

        static bool finishPatched;
        public static void Finish()
        {
            if (finishPatched) return;
            finishPatched = true;
            try
            {
                var h = new Harmony("nonze.no035compat.patcher");
                var pfx = new HarmonyMethod(typeof(Patcher), nameof(AccessToolsMethodPrefix));
                var m1 = typeof(AccessTools).GetMethod("Method", new[] { typeof(Type), typeof(string), typeof(Type[]), typeof(Type[]) });
                var m2 = typeof(AccessTools).GetMethod("DeclaredMethod", new[] { typeof(Type), typeof(string), typeof(Type[]), typeof(Type[]) });
                if (m1 != null) h.Patch(m1, prefix: pfx);
                if (m2 != null) h.Patch(m2, prefix: pfx);
            }
            catch { }
        }

        static bool AccessToolsMethodPrefix(Type type, string name, Type[] parameters, Type[] generics, ref System.Reflection.MethodInfo __result)
        {
            if (type == null || string.IsNullOrEmpty(name) || parameters != null) return true;
            try
            {
                const System.Reflection.BindingFlags allFlags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
                var candidates = new List<System.Reflection.MethodInfo>();
                for (Type cur = type; cur != null; cur = cur.BaseType)
                {
                    foreach (var m in cur.GetMethods(allFlags))
                    {
                        if (m.Name == name) candidates.Add(m);
                    }
                    if (candidates.Count > 0) break;
                }
                if (candidates.Count <= 1) return true;

                bool hasShim = false;
                var nonShims = new List<System.Reflection.MethodInfo>(candidates.Count);
                for (int i = 0; i < candidates.Count; i++)
                {
                    var m = candidates[i];
                    var obs = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<ObsoleteAttribute>(m, false);
                    if (obs != null && obs.Message == "NO035CompatShim")
                        hasShim = true;
                    else
                        nonShims.Add(m);
                }
                if (hasShim && nonShims.Count == 1)
                {
                    var chosen = nonShims[0];
                    if (generics != null && chosen.IsGenericMethodDefinition)
                        chosen = chosen.MakeGenericMethod(generics);
                    __result = chosen;
                    return false;
                }
            }
            catch { }
            return true;
        }

        static void PatchPhysicsModule(ModuleDefinition mod)
        {
            var physMat = mod.GetType("UnityEngine.PhysicsMaterial");
            if (physMat == null) return;

            var legacyPhysMat = mod.GetType("UnityEngine.PhysicMaterial");
            if (legacyPhysMat == null)
            {
                legacyPhysMat = new TypeDefinition("UnityEngine", "PhysicMaterial",
                    TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
                    physMat);
                var baseCtor = physMat.Methods.FirstOrDefault(m => m.IsConstructor && m.Parameters.Count == 0);
                if (baseCtor != null)
                {
                    var ctor = new MethodDefinition(".ctor",
                        MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                        mod.TypeSystem.Void);
                    ctor.Body = new MethodBody(ctor);
                    var il = ctor.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, baseCtor);
                    il.Emit(OpCodes.Ret);
                    legacyPhysMat.Methods.Add(ctor);
                }
                mod.Types.Add(legacyPhysMat);
            }

            var collider = mod.GetType("UnityEngine.Collider");
            if (collider != null)
            {
                foreach (var getterName in new[] { "get_sharedMaterial", "get_material" })
                {
                    if (!collider.Methods.Any(m => m.Name == getterName && m.ReturnType.FullName == "UnityEngine.PhysicMaterial"))
                    {
                        var gm = new MethodDefinition(getterName, MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, legacyPhysMat);
                        gm.Body = new MethodBody(gm);
                        var il = gm.Body.GetILProcessor();
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ret);
                        collider.Methods.Add(gm);
                    }
                }

                foreach (var setterName in new[] { "set_sharedMaterial", "set_material" })
                {
                    if (!collider.Methods.Any(m => m.Name == setterName && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.PhysicMaterial"))
                    {
                        var newSetter = collider.Methods.FirstOrDefault(m => m.Name == setterName && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.PhysicsMaterial");
                        var sm = new MethodDefinition(setterName, MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.Void);
                        sm.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, legacyPhysMat));
                        sm.Body = new MethodBody(sm);
                        var il = sm.Body.GetILProcessor();
                        if (newSetter != null)
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldarg_1);
                            il.Emit(OpCodes.Call, newSetter);
                        }
                        il.Emit(OpCodes.Ret);
                        collider.Methods.Add(sm);
                    }
                }
            }
        }

        static void PatchAssemblyCSharp(ModuleDefinition mod)
        {
            var listOpenRef = mod.ImportReference(typeof(List<>));
            var actionRef = mod.ImportReference(typeof(Action));

            // 1. Loadout.weapons (List<WeaponMount>)
            var loadout = mod.GetType("NuclearOption.SavedMission.Loadout");
            var weaponMount = mod.GetType("WeaponMount");
            if (loadout != null && weaponMount != null && !loadout.Fields.Any(f => f.Name == "weapons"))
            {
                var listWm = new GenericInstanceType(listOpenRef);
                listWm.GenericArguments.Add(weaponMount);
                loadout.Fields.Add(new FieldDefinition("weapons", FieldAttributes.Public | FieldAttributes.NotSerialized, listWm));
            }

            // 2. AircraftParameters.loadouts (List<Loadout>)
            var acParams = mod.GetType("AircraftParameters");
            if (acParams != null && loadout != null && !acParams.Fields.Any(f => f.Name == "loadouts"))
            {
                var listLoadout = new GenericInstanceType(listOpenRef);
                listLoadout.GenericArguments.Add(loadout);
                acParams.Fields.Add(new FieldDefinition("loadouts", FieldAttributes.Public | FieldAttributes.NotSerialized, listLoadout));
            }

            // 3. Rearmer.Unit (Unit)
            var rearmer = mod.GetType("Rearmer");
            var unit = mod.GetType("Unit");
            if (rearmer != null && unit != null && !rearmer.Fields.Any(f => f.Name == "Unit"))
                rearmer.Fields.Add(new FieldDefinition("Unit", FieldAttributes.Public | FieldAttributes.NotSerialized, unit));

            // 4 & 8. IEngine.SetCockpitSounds & SetInteriorSounds default implementations
            var iEngine = mod.GetType("IEngine");
            if (iEngine != null)
            {
                var scs = iEngine.Methods.FirstOrDefault(m => m.Name == "SetCockpitSounds");
                if (scs != null && scs.IsAbstract)
                {
                    scs.IsAbstract = false;
                    scs.Body = new MethodBody(scs);
                    scs.Body.GetILProcessor().Emit(OpCodes.Ret);
                }
                if (!iEngine.Methods.Any(m => m.Name == "SetInteriorSounds"))
                {
                    var sis = new MethodDefinition("SetInteriorSounds", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual, mod.TypeSystem.Void);
                    sis.Parameters.Add(new ParameterDefinition("interior", ParameterAttributes.None, mod.TypeSystem.Boolean));
                    sis.Body = new MethodBody(sis);
                    sis.Body.GetILProcessor().Emit(OpCodes.Ret);
                    iEngine.Methods.Add(sis);
                }
            }

            // 5 & 12 & 13. UnitPart.id, onPartDetached, onParentDetached, detachedFromUnit, AttachInfo.detachedFromParentPart
            var unitPart = mod.GetType("UnitPart");
            if (unitPart != null)
            {
                if (!unitPart.Fields.Any(f => f.Name == "id" && f.FieldType.FullName == "System.Byte"))
                    unitPart.Fields.Add(new FieldDefinition("id", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Byte));
                if (!unitPart.Fields.Any(f => f.Name == "detachedFromUnit"))
                    unitPart.Fields.Add(new FieldDefinition("detachedFromUnit", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));

                var attachInfo = unitPart.NestedTypes.FirstOrDefault(t => t.Name == "AttachInfo");
                if (attachInfo != null)
                {
                    if (!attachInfo.Fields.Any(f => f.Name == "detachedFromParentPart"))
                        attachInfo.Fields.Add(new FieldDefinition("detachedFromParentPart", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));
                    if (!attachInfo.Fields.Any(f => f.Name == "attachmentStrength"))
                        attachInfo.Fields.Add(new FieldDefinition("attachmentStrength", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                }

                var actionOpen = mod.ImportReference(typeof(Action<>));
                var actionUp = new GenericInstanceType(actionOpen);
                actionUp.GenericArguments.Add(unitPart);
                foreach (var evName in new[] { "add_onPartDetached", "remove_onPartDetached", "add_onParentDetached", "remove_onParentDetached" })
                {
                    if (!unitPart.Methods.Any(m => m.Name == evName))
                        unitPart.Methods.Add(MakeNoOpMethod(evName, MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionUp)));
                }
            }

            // 6. CountermeasureManager.activeIndex (byte)
            var cmMgr = mod.GetType("CountermeasureManager");
            if (cmMgr != null && !cmMgr.Fields.Any(f => f.Name == "activeIndex" && f.FieldType.FullName == "System.Byte"))
                cmMgr.Fields.Add(new FieldDefinition("activeIndex", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Byte));

            // 7. HardpointSet.weaponMount (WeaponMount)
            var hpSet = mod.GetType("HardpointSet");
            if (hpSet != null && weaponMount != null && !hpSet.Fields.Any(f => f.Name == "weaponMount"))
                hpSet.Fields.Add(new FieldDefinition("weaponMount", FieldAttributes.Public | FieldAttributes.NotSerialized, weaponMount));

            // 9. Encyclopedia.Preload(CancellationToken) -> UniTask
            var enc = mod.GetType("Encyclopedia");
            var finishLoad = enc?.Methods.FirstOrDefault(m => m.Name == "FinishLoad" && m.Parameters.Count == 1);
            TypeReference uniTaskType = finishLoad?.ReturnType;
            TypeReference cancelTokenType = finishLoad?.Parameters[0].ParameterType;
            if (enc != null && uniTaskType != null && cancelTokenType != null && !enc.Methods.Any(m => m.Name == "Preload"))
            {
                var preload = new MethodDefinition("Preload", MethodAttributes.Public | MethodAttributes.HideBySig, uniTaskType);
                preload.Parameters.Add(new ParameterDefinition("cancel", ParameterAttributes.None, cancelTokenType));
                EmitDefaultReturn(preload, uniTaskType);
                enc.Methods.Add(preload);
            }

            // 10. ResourcesAsyncLoader.LoadPrefab(string, CancellationToken, Action<GameObject>) -> UniTask
            var resLoader = mod.GetType("ResourcesAsyncLoader");
            var createGo = resLoader?.Methods.FirstOrDefault(m => m.Name == "Create" && !m.HasGenericParameters && m.Parameters.Count == 2);
            TypeReference actionGoType = createGo?.Parameters[1].ParameterType;
            if (resLoader != null && uniTaskType != null && cancelTokenType != null && actionGoType != null && !resLoader.Methods.Any(m => m.Name == "LoadPrefab"))
            {
                var lp = new MethodDefinition("LoadPrefab", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, uniTaskType);
                lp.Parameters.Add(new ParameterDefinition("path", ParameterAttributes.None, mod.TypeSystem.String));
                lp.Parameters.Add(new ParameterDefinition("cancel", ParameterAttributes.None, cancelTokenType));
                lp.Parameters.Add(new ParameterDefinition("callback", ParameterAttributes.None, actionGoType));
                EmitDefaultReturn(lp, uniTaskType);
                resLoader.Methods.Add(lp);
            }

            // 11. Aircraft.Countermeasures(bool, byte) -> forwards to Countermeasures(bool, Nullable<byte>)
            var ac = mod.GetType("Aircraft");
            var cmNew = ac?.Methods.FirstOrDefault(m => m.Name == "Countermeasures" && m.Parameters.Count == 2 && m.Parameters[1].ParameterType.FullName.Contains("Nullable"));
            if (ac != null && cmNew != null && !ac.Methods.Any(m => m.Name == "Countermeasures" && m.Parameters.Count == 2 && m.Parameters[1].ParameterType.FullName == "System.Byte"))
            {
                var ctor = mod.ImportReference(typeof(Nullable<byte>).GetConstructor(new[] { typeof(byte) }));
                var cmOld = new MethodDefinition("Countermeasures", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
                cmOld.Parameters.Add(new ParameterDefinition("active", ParameterAttributes.None, mod.TypeSystem.Boolean));
                cmOld.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, mod.TypeSystem.Byte));
                cmOld.Body = new MethodBody(cmOld);
                var il = cmOld.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Call, cmNew);
                il.Emit(OpCodes.Ret);
                ac.Methods.Add(cmOld);
            }

            // 14. AIHeloTransportState.TransportDestination, lastLandingSpotCheck, transportDestination
            var helo = mod.GetType("AIHeloTransportState");
            if (helo != null)
            {
                var td = EnsureNestedClass(helo, "TransportDestination", mod);
                if (!helo.Fields.Any(f => f.Name == "lastLandingSpotCheck"))
                    helo.Fields.Add(new FieldDefinition("lastLandingSpotCheck", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                if (!helo.Fields.Any(f => f.Name == "transportDestination"))
                    helo.Fields.Add(new FieldDefinition("transportDestination", FieldAttributes.Public | FieldAttributes.NotSerialized, td));
            }

            // 15. NuclearOption.SceneLoading.MapLoader.SceneKey
            var mapLoader = mod.GetType("NuclearOption.SceneLoading.MapLoader");
            if (mapLoader != null)
                EnsureNestedClass(mapLoader, "SceneKey", mod);

            // 16. PlayerSettings.clickDelay + remove_OnApplyOptions
            var ps = mod.GetType("PlayerSettings");
            if (ps != null)
            {
                if (!ps.Fields.Any(f => f.Name == "clickDelay"))
                    ps.Fields.Add(new FieldDefinition("clickDelay", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                if (!ps.Methods.Any(m => m.Name == "remove_OnApplyOptions"))
                    ps.Methods.Add(MakeNoOpMethod("remove_OnApplyOptions", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionRef)));
            }

            // 17. SubmunitionDispenser.dmgID
            var sub = mod.GetType("SubmunitionDispenser");
            if (sub != null && !sub.Fields.Any(f => f.Name == "dmgID"))
                sub.Fields.Add(new FieldDefinition("dmgID", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Byte));

            // 18. ThemeManager.add/remove_ThemeGroupChanged
            var tm = mod.GetType("NuclearOption.UIStyleSystem.ThemeManager");
            if (tm != null)
            {
                foreach (var ev in new[] { "add_ThemeGroupChanged", "remove_ThemeGroupChanged" })
                {
                    if (!tm.Methods.Any(m => m.Name == ev))
                        tm.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionRef)));
                }
            }

            // 19. Unit.set_NetworkunitName / set_NetworkstartPosition / set_NetworkstartRotation
            if (unit != null)
            {
                var unitNameField = unit.Fields.FirstOrDefault(f => f.Name == "unitName");
                if (!unit.Methods.Any(m => m.Name == "set_NetworkunitName"))
                {
                    var m = new MethodDefinition("set_NetworkunitName", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.Void);
                    m.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, mod.TypeSystem.String));
                    m.Body = new MethodBody(m);
                    var il = m.Body.GetILProcessor();
                    if (unitNameField != null)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Stfld, unitNameField);
                    }
                    il.Emit(OpCodes.Ret);
                    unit.Methods.Add(m);
                }

                var globalPos = mod.GetType("GlobalPosition");
                if (globalPos != null && !unit.Methods.Any(m => m.Name == "set_NetworkstartPosition"))
                    unit.Methods.Add(MakeNoOpMethod("set_NetworkstartPosition", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.Void, ("value", globalPos)));

                var quatType = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.Quaternion");
                if (quatType != null && !unit.Methods.Any(m => m.Name == "set_NetworkstartRotation"))
                    unit.Methods.Add(MakeNoOpMethod("set_NetworkstartRotation", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.Void, ("value", quatType)));

                if (globalPos != null && !unit.Fields.Any(f => f.Name == "startPosition"))
                    unit.Fields.Add(new FieldDefinition("startPosition", FieldAttributes.Public | FieldAttributes.NotSerialized, globalPos));
                if (quatType != null && !unit.Fields.Any(f => f.Name == "startRotation"))
                    unit.Fields.Add(new FieldDefinition("startRotation", FieldAttributes.Public | FieldAttributes.NotSerialized, quatType));
            }

            // 20. Airbase.TrySpawnAircraft (5 args -> 6 args)
            var airbase = mod.GetType("Airbase");
            var spawnNew = airbase?.Methods.FirstOrDefault(m => m.Name == "TrySpawnAircraft" && m.Parameters.Count == 6);
            if (airbase != null && spawnNew != null && !airbase.Methods.Any(m => m.Name == "TrySpawnAircraft" && m.Parameters.Count == 5))
            {
                var spawnOld = new MethodDefinition("TrySpawnAircraft", MethodAttributes.Public | MethodAttributes.HideBySig, spawnNew.ReturnType);
                for (int i = 0; i < 4; i++)
                    spawnOld.Parameters.Add(new ParameterDefinition(spawnNew.Parameters[i].Name, ParameterAttributes.None, spawnNew.Parameters[i].ParameterType));
                spawnOld.Parameters.Add(new ParameterDefinition("fuelLevel", ParameterAttributes.None, mod.TypeSystem.Single));
                spawnOld.Body = new MethodBody(spawnOld);
                var il = spawnOld.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_S, spawnOld.Parameters[3]);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldarg_S, spawnOld.Parameters[4]);
                il.Emit(OpCodes.Call, spawnNew);
                il.Emit(OpCodes.Ret);
                airbase.Methods.Add(spawnOld);
            }

            // 21. CombatAI.AnalyzeTarget skipped (adding an overload triggers AmbiguousMatchException in Centurion/shippack1/MC-260)

            // 22. GameAssets legacy PhysicMaterial fields (terrainMaterial, debrisMaterial, frictionlessMaterial, WaterMaterial)
            var gameAssets = mod.GetType("GameAssets");
            var physScope = mod.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.PhysicsModule");
            if (gameAssets != null && physScope != null)
            {
                var legacyPmRef = new TypeReference("UnityEngine", "PhysicMaterial", mod, physScope);
                foreach (var pmName in new[] { "terrainMaterial", "debrisMaterial", "frictionlessMaterial", "WaterMaterial" })
                {
                    if (!gameAssets.Fields.Any(f => f.Name == pmName && f.FieldType.Name == "PhysicMaterial"))
                        gameAssets.Fields.Add(new FieldDefinition(pmName, FieldAttributes.Public | FieldAttributes.NotSerialized, legacyPmRef));
                }
            }

            // 23. MountedCargo : MonoBehaviour (+ UnitDefinition cargo)
            var mountedCargoType = mod.GetType("MountedCargo");
            if (mountedCargoType == null)
            {
                var monoBeh = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.MonoBehaviour");
                var monoCtor = mod.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(m => m.Name == ".ctor" && m.DeclaringType?.FullName == "UnityEngine.MonoBehaviour");
                if (monoBeh != null && monoCtor != null)
                {
                    mountedCargoType = new TypeDefinition("", "MountedCargo", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit, monoBeh);
                    var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
                    ctor.Body = new MethodBody(ctor);
                    var il = ctor.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, monoCtor);
                    il.Emit(OpCodes.Ret);
                    mountedCargoType.Methods.Add(ctor);
                    mod.Types.Add(mountedCargoType);
                }
            }
            var unitDef = mod.GetType("UnitDefinition");
            if (mountedCargoType != null && unitDef != null && !mountedCargoType.Fields.Any(f => f.Name == "cargo"))
                mountedCargoType.Fields.Add(new FieldDefinition("cargo", FieldAttributes.Public | FieldAttributes.NotSerialized, unitDef));

            // 24. NetworkManagerNuclearOption.Preload(CancellationToken) -> UniTask
            var nmno = mod.GetType("NuclearOption.Networking.NetworkManagerNuclearOption");
            if (nmno != null && uniTaskType != null && cancelTokenType != null && !nmno.Methods.Any(m => m.Name == "Preload"))
            {
                var preload = new MethodDefinition("Preload", MethodAttributes.Public | MethodAttributes.HideBySig, uniTaskType);
                preload.Parameters.Add(new ParameterDefinition("cancel", ParameterAttributes.None, cancelTokenType));
                EmitDefaultReturn(preload, uniTaskType);
                nmno.Methods.Add(preload);
            }

            // 25. UnitPart.collisionSize (Vector3)
            var vec3Type = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.Vector3");
            if (unitPart != null && vec3Type != null && !unitPart.Fields.Any(f => f.Name == "collisionSize"))
                unitPart.Fields.Add(new FieldDefinition("collisionSize", FieldAttributes.Public | FieldAttributes.NotSerialized, vec3Type));

            // 26. WeaponChecker.MountAllowedCost(WeaponMount, HardpointSet, out float) -> bool
            var wc = mod.GetType("WeaponChecker");
            if (wc != null && weaponMount != null && hpSet != null && !wc.Methods.Any(m => m.Name == "MountAllowedCost"))
            {
                var mac = new MethodDefinition("MountAllowedCost", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Boolean);
                mac.Parameters.Add(new ParameterDefinition("mount", ParameterAttributes.None, weaponMount));
                mac.Parameters.Add(new ParameterDefinition("hardpointSet", ParameterAttributes.None, hpSet));
                mac.Parameters.Add(new ParameterDefinition("cost", ParameterAttributes.Out, new ByReferenceType(mod.TypeSystem.Single)));
                mac.Body = new MethodBody(mac);
                var il = mac.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stind_R4);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                wc.Methods.Add(mac);
            }

            // 27. AIHeloTransportState/TransportDestination fields & MapLoader/SceneKey.Path
            if (helo != null)
            {
                var td = helo.NestedTypes.FirstOrDefault(t => t.Name == "TransportDestination");
                var globalPos = mod.GetType("GlobalPosition");
                if (td != null)
                {
                    if (globalPos != null && !td.Fields.Any(f => f.Name == "touchdownPoint"))
                        td.Fields.Add(new FieldDefinition("touchdownPoint", FieldAttributes.Public | FieldAttributes.NotSerialized, globalPos));
                    if (!td.Fields.Any(f => f.Name == "dropConditionsMet"))
                        td.Fields.Add(new FieldDefinition("dropConditionsMet", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));
                    if (!td.Fields.Any(f => f.Name == "validMission"))
                        td.Fields.Add(new FieldDefinition("validMission", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));
                    if (!td.Fields.Any(f => f.Name == "slope"))
                        td.Fields.Add(new FieldDefinition("slope", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                }
            }
            if (mapLoader != null)
            {
                var sk = mapLoader.NestedTypes.FirstOrDefault(t => t.Name == "SceneKey");
                if (sk != null && !sk.Fields.Any(f => f.Name == "Path"))
                    sk.Fields.Add(new FieldDefinition("Path", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.String));
            }

            // 28. LevelInfo.get_roadNetwork()
            var levelInfo = mod.GetType("LevelInfo");
            var roadNetField = levelInfo?.Fields.FirstOrDefault(f => f.Name == "roadNetwork");
            if (levelInfo != null && roadNetField != null && !levelInfo.Methods.Any(m => m.Name == "get_roadNetwork"))
            {
                var grn = new MethodDefinition("get_roadNetwork", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, roadNetField.FieldType);
                grn.Body = new MethodBody(grn);
                var il = grn.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, roadNetField);
                il.Emit(OpCodes.Ret);
                levelInfo.Methods.Add(grn);
            }

            // 29. RoadPathfinding.RoadNetwork.TryGetNearestPoint(3 args -> 4 args)
            var roadNet = mod.GetType("RoadPathfinding.RoadNetwork");
            var tgnpNew = roadNet?.Methods.FirstOrDefault(m => m.Name == "TryGetNearestPoint" && m.Parameters.Count == 4);
            if (roadNet != null && tgnpNew != null && !roadNet.Methods.Any(m => m.Name == "TryGetNearestPoint" && m.Parameters.Count == 3))
            {
                var tgnpOld = new MethodDefinition("TryGetNearestPoint", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Boolean);
                for (int i = 0; i < 3; i++)
                    tgnpOld.Parameters.Add(new ParameterDefinition(tgnpNew.Parameters[i].Name, tgnpNew.Parameters[i].Attributes, tgnpNew.Parameters[i].ParameterType));
                var roadParamType = tgnpNew.Parameters[3].ParameterType as ByReferenceType;
                if (roadParamType != null)
                {
                    tgnpOld.Body = new MethodBody(tgnpOld);
                    tgnpOld.Body.InitLocals = true;
                    var dummyRoad = new VariableDefinition(roadParamType.ElementType);
                    tgnpOld.Body.Variables.Add(dummyRoad);
                    var il = tgnpOld.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldloca_S, dummyRoad);
                    il.Emit(OpCodes.Call, tgnpNew);
                    il.Emit(OpCodes.Ret);
                    roadNet.Methods.Add(tgnpOld);
                }
            }

            // 30. UnitCommand.SetDestination(GlobalPosition, bool)
            var unitCmd = mod.GetType("UnitCommand");
            var globalPos2 = mod.GetType("GlobalPosition");
            if (unitCmd != null && globalPos2 != null && !unitCmd.Methods.Any(m => m.Name == "SetDestination" && m.Parameters.Count == 2))
            {
                unitCmd.Methods.Add(MakeNoOpMethod("SetDestination", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("waypoint", globalPos2), ("playerCommand", mod.TypeSystem.Boolean)));
            }

            // 31. UnitRegistry.customIDLookup (static Dictionary<string, Unit>)
            var unitReg = mod.GetType("UnitRegistry");
            if (unitReg != null && unit != null && !unitReg.Fields.Any(f => f.Name == "customIDLookup"))
            {
                var dictOpen = mod.ImportReference(typeof(Dictionary<,>));
                var dictStrUnit = new GenericInstanceType(dictOpen);
                dictStrUnit.GenericArguments.Add(mod.TypeSystem.String);
                dictStrUnit.GenericArguments.Add(unit);
                unitReg.Fields.Add(new FieldDefinition("customIDLookup", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.NotSerialized, dictStrUnit));
            }

            // 32. Unit.DetachPart(byte, Vector3, Vector3) & UnitPart.Detach(Vector3, Vector3)
            if (unit != null && vec3Type != null && !unit.Methods.Any(m => m.Name == "DetachPart" && m.Parameters.Count == 3))
            {
                unit.Methods.Add(MakeNoOpMethod("DetachPart", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("id", mod.TypeSystem.Byte), ("velocity", vec3Type), ("angularVelocity", vec3Type)));
            }
            if (unitPart != null && vec3Type != null && !unitPart.Methods.Any(m => m.Name == "Detach" && m.Parameters.Count == 2))
            {
                unitPart.Methods.Add(MakeNoOpMethod("Detach", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("velocity", vec3Type), ("angularVelocity", vec3Type)));
            }

            // 33. Turbojet / Turbofan / JetNozzle / Missile 0.34 fields
            var turbojet = mod.GetType("Turbojet");
            var spoolAudio = turbojet?.Fields.FirstOrDefault(f => f.Name == "turbineSpoolAudio");
            if (turbojet != null && spoolAudio != null)
            {
                if (!turbojet.Fields.Any(f => f.Name == "turbineAudio"))
                    turbojet.Fields.Add(new FieldDefinition("turbineAudio", FieldAttributes.Public | FieldAttributes.NotSerialized, spoolAudio.FieldType));
                if (!turbojet.Fields.Any(f => f.Name == "turbineMaxPitch"))
                    turbojet.Fields.Add(new FieldDefinition("turbineMaxPitch", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
            }

            var turbofan = mod.GetType("Turbofan");
            var tfSpool = turbofan?.Fields.FirstOrDefault(f => f.Name == "turbineSpoolAudio");
            if (turbofan != null && tfSpool != null && !turbofan.Fields.Any(f => f.Name == "turbineAudio"))
                turbofan.Fields.Add(new FieldDefinition("turbineAudio", FieldAttributes.Public | FieldAttributes.NotSerialized, tfSpool.FieldType));

            var jetNozzle = mod.GetType("JetNozzle");
            if (jetNozzle != null && spoolAudio != null)
            {
                if (!jetNozzle.Fields.Any(f => f.Name == "thrustAudio"))
                    jetNozzle.Fields.Add(new FieldDefinition("thrustAudio", FieldAttributes.Public | FieldAttributes.NotSerialized, spoolAudio.FieldType));
                if (!jetNozzle.Fields.Any(f => f.Name == "thrustMaxVolume"))
                    jetNozzle.Fields.Add(new FieldDefinition("thrustMaxVolume", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
            }

            var missile = mod.GetType("Missile");
            if (missile != null && !missile.Fields.Any(f => f.Name == "ignition"))
                missile.Fields.Add(new FieldDefinition("ignition", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));

            // --- v2.1.0 Complete 0.34 <-> 0.35 API Shims ---
            var objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes));
            var spriteType = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.Sprite");
            var audioClipType = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.AudioClip");
            var actionOpenRef = mod.ImportReference(typeof(Action<>));

            // 34. All 7 removed public types
            foreach (var spec in new (string ns, string name)[] {
                ("", "RelaxedStabilityController"),
                ("", "AoALimiter"),
                ("", "LoadingFade"),
                ("", "VehicleFormation"),
                ("NuclearOption.SceneLoading", "NetworkMap"),
                ("", "RewiredSaveDataMigrator")
            })
            {
                string full = string.IsNullOrEmpty(spec.ns) ? spec.name : $"{spec.ns}.{spec.name}";
                if (mod.GetType(full) == null)
                {
                    var td = new TypeDefinition(spec.ns, spec.name, TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit, mod.TypeSystem.Object);
                    var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
                    ctor.Body = new MethodBody(ctor);
                    var il = ctor.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, objCtor);
                    il.Emit(OpCodes.Ret);
                    td.Methods.Add(ctor);
                    mod.Types.Add(td);
                }
            }
            if (mod.GetType("ISyncedPart") == null)
                mod.Types.Add(new TypeDefinition("", "ISyncedPart", TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract));

            // 35. Removed/changed public fields
            var pilot = mod.GetType("Pilot");
            var rscType = mod.GetType("RelaxedStabilityController");
            if (pilot != null && rscType != null && !pilot.Fields.Any(f => f.Name == "relaxedStabilityController"))
                pilot.Fields.Add(new FieldDefinition("relaxedStabilityController", FieldAttributes.Public | FieldAttributes.NotSerialized, rscType));

            var combatHud = mod.GetType("CombatHUD");
            if (combatHud != null && spriteType != null)
            {
                if (!combatHud.Fields.Any(f => f.Name == "minimizedFriendly"))
                    combatHud.Fields.Add(new FieldDefinition("minimizedFriendly", FieldAttributes.Public | FieldAttributes.NotSerialized, spriteType));
                if (!combatHud.Fields.Any(f => f.Name == "minimizedHostile"))
                    combatHud.Fields.Add(new FieldDefinition("minimizedHostile", FieldAttributes.Public | FieldAttributes.NotSerialized, spriteType));
            }

            var faction = mod.GetType("Faction");
            if (faction != null && audioClipType != null)
            {
                if (!faction.Fields.Any(f => f.Name == "theme"))
                    faction.Fields.Add(new FieldDefinition("theme", FieldAttributes.Public | FieldAttributes.NotSerialized, audioClipType));
                if (!faction.Fields.Any(f => f.Name == "idleTheme"))
                    faction.Fields.Add(new FieldDefinition("idleTheme", FieldAttributes.Public | FieldAttributes.NotSerialized, audioClipType));
            }

            if (gameAssets != null && audioClipType != null && !gameAssets.Fields.Any(f => f.Name == "nuclearEscalationMusic"))
                gameAssets.Fields.Add(new FieldDefinition("nuclearEscalationMusic", FieldAttributes.Public | FieldAttributes.NotSerialized, audioClipType));

            if (ps != null)
            {
                if (!ps.Fields.Any(f => f.Name == "hmdHideDist"))
                    ps.Fields.Add(new FieldDefinition("hmdHideDist", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                if (!ps.Fields.Any(f => f.Name == "hudWeapons" && f.FieldType.FullName == "System.Boolean"))
                    ps.Fields.Add(new FieldDefinition("hudWeapons", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.NotSerialized, mod.TypeSystem.Boolean));
            }

            var parachute = mod.GetType("Parachute");
            if (parachute != null && !parachute.Fields.Any(f => f.Name == "onUnitLanded"))
                parachute.Fields.Add(new FieldDefinition("onUnitLanded", FieldAttributes.Public | FieldAttributes.NotSerialized, actionRef));

            var randomSound = mod.GetType("RandomSound");
            if (randomSound != null)
            {
                if (!randomSound.Fields.Any(f => f.Name == "pitchVariation"))
                    randomSound.Fields.Add(new FieldDefinition("pitchVariation", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
                if (!randomSound.Fields.Any(f => f.Name == "volumeVariation"))
                    randomSound.Fields.Add(new FieldDefinition("volumeVariation", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.Single));
            }

            var aeroFields = mod.GetType("NuclearOption.Jobs.AeroPartFields");
            if (aeroFields != null && vec3Type != null && !aeroFields.Fields.Any(f => f.Name == "collisionSize"))
                aeroFields.Fields.Add(new FieldDefinition("collisionSize", FieldAttributes.Public | FieldAttributes.NotSerialized, vec3Type));

            var thm = mod.GetType("NuclearOption.Effects.TerrainHeightMap");
            if (thm != null && physScope != null && !thm.Fields.Any(f => f.Name == "terrainPhysicMaterials" && f.FieldType.FullName.Contains("PhysicMaterial")))
            {
                var legacyPmRef = new TypeReference("UnityEngine", "PhysicMaterial", mod, physScope);
                thm.Fields.Add(new FieldDefinition("terrainPhysicMaterials", FieldAttributes.Public | FieldAttributes.NotSerialized, new ArrayType(legacyPmRef)));
            }

            var mapDetails = mod.GetType("NuclearOption.SceneLoading.MapDetails");
            if (mapDetails != null && !mapDetails.Fields.Any(f => f.Name == "PrefabName"))
                mapDetails.Fields.Add(new FieldDefinition("PrefabName", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.String));

            if (mapLoader != null)
            {
                if (!mapLoader.Fields.Any(f => f.Name == "GameScenes"))
                    mapLoader.Fields.Add(new FieldDefinition("GameScenes", FieldAttributes.Public | FieldAttributes.NotSerialized, new ArrayType(mod.TypeSystem.String)));
                if (!mapLoader.Fields.Any(f => f.Name == "GameWorldScene"))
                    mapLoader.Fields.Add(new FieldDefinition("GameWorldScene", FieldAttributes.Public | FieldAttributes.NotSerialized, mod.TypeSystem.String));
            }

            // 36. Hardpoint.SpawnMount(Aircraft, WeaponMount) -> GameObject
            var hardpoint = mod.GetType("Hardpoint");
            var spawnMountNew = hardpoint?.Methods.FirstOrDefault(m => m.Name == "SpawnMount" && m.Parameters.Count == 3);
            var loadoutMount = loadout?.NestedTypes.FirstOrDefault(t => t.Name == "Mount");
            var lmCtor = loadoutMount?.Methods.FirstOrDefault(m => m.IsConstructor && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.Name == "WeaponMount");
            if (hardpoint != null && ac != null && weaponMount != null && spawnMountNew != null && lmCtor != null &&
                !hardpoint.Methods.Any(m => m.Name == "SpawnMount" && m.Parameters.Count == 2))
            {
                var smOld = new MethodDefinition("SpawnMount", MethodAttributes.Public | MethodAttributes.HideBySig, spawnMountNew.ReturnType);
                smOld.Parameters.Add(new ParameterDefinition("aircraft", ParameterAttributes.None, ac));
                smOld.Parameters.Add(new ParameterDefinition("weaponMount", ParameterAttributes.None, weaponMount));
                smOld.Body = new MethodBody(smOld);
                var il = smOld.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Newobj, lmCtor);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, spawnMountNew);
                il.Emit(OpCodes.Ret);
                hardpoint.Methods.Add(smOld);
            }

            // 37. Hangar.TrySpawnAircraft(5 args) skipped (overload triggers AmbiguousMatchException in Icarus)
            // 37b. Rename AutopilotPlane/AutopilotHelo AutoAim first param to "destination" for Centurion/NavalPower Harmony patches
            foreach (var apTypeName in new[] { "AutopilotPlane", "AutopilotHelo" })
            {
                var apt = mod.GetType(apTypeName);
                var aa = apt?.Methods.FirstOrDefault(m => m.Name == "AutoAim" && m.Parameters.Count > 0 && m.Parameters[0].Name == "toDestination");
                if (aa != null)
                    aa.Parameters[0].Name = "destination";
            }

            // 38. Factory.SetFactory(string productionType, float rate), WeaponChecker.VetLoadout(5 args)
            var factory = mod.GetType("Factory");
            if (factory != null && !factory.Methods.Any(m => m.Name == "SetFactory" && m.Parameters.Count == 2))
                factory.Methods.Add(MakeNoOpMethod("SetFactory", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("productionType", mod.TypeSystem.String), ("rate", mod.TypeSystem.Single)));

            var vet6 = wc?.Methods.FirstOrDefault(m => m.Name == "VetLoadout" && m.Parameters.Count == 6);
            if (wc != null && vet6 != null && !wc.Methods.Any(m => m.Name == "VetLoadout" && m.Parameters.Count == 5))
            {
                wc.Methods.Add(MakeNoOpMethod("VetLoadout", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("def", vet6.Parameters[0].ParameterType),
                    ("loadout", vet6.Parameters[1].ParameterType),
                    ("player", vet6.Parameters[2].ParameterType),
                    ("airbase", vet6.Parameters[3].ParameterType),
                    ("netPlayer", vet6.Parameters[5].ParameterType)));
            }

            // 39. SetInteriorSounds(bool) on all engine/rotor types
            foreach (var engName in new[] { "Turbojet", "Turbofan", "TurbineEngine", "RotorShaft", "PropFan", "DuctedFan", "ConstantSpeedProp" })
            {
                var et = mod.GetType(engName);
                if (et == null || et.Methods.Any(m => m.Name == "SetInteriorSounds")) continue;
                var scs = et.Methods.FirstOrDefault(m => m.Name == "SetCockpitSounds" && m.Parameters.Count == 1);
                var sis = new MethodDefinition("SetInteriorSounds", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void);
                sis.Parameters.Add(new ParameterDefinition("interior", ParameterAttributes.None, mod.TypeSystem.Boolean));
                sis.Body = new MethodBody(sis);
                var il = sis.Body.GetILProcessor();
                if (scs != null)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, scs);
                }
                il.Emit(OpCodes.Ret);
                et.Methods.Add(sis);
            }

            // 40. Detach(Vector3, Vector3) on IDamageable and all part types
            var iDmg = mod.GetType("IDamageable");
            if (iDmg != null && vec3Type != null && !iDmg.Methods.Any(m => m.Name == "Detach" && m.Parameters.Count == 2))
                iDmg.Methods.Add(MakeNoOpMethod("Detach", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual, mod.TypeSystem.Void,
                    ("velocity", vec3Type), ("angularVelocity", vec3Type)));

            if (vec3Type != null)
            {
                foreach (var dtName in new[] { "AeroPart", "ShipPart", "Pilot", "PilotDismounted", "SoftBodyRotor", "SubmunitionDispenser", "SwashRotor", "Turbofan", "Missile", "MapBuilding" })
                {
                    var dt = mod.GetType(dtName);
                    if (dt != null && !dt.Methods.Any(m => m.Name == "Detach" && m.Parameters.Count == 2))
                        dt.Methods.Add(MakeNoOpMethod("Detach", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                            ("velocity", vec3Type), ("angularVelocity", vec3Type)));
                }
            }

            // 41. Unit getters + DeregisterDamageable + UnitRegistry.RegisterCustomID
            if (unit != null)
            {
                var unitNameField = unit.Fields.FirstOrDefault(f => f.Name == "unitName");
                if (unitNameField != null && !unit.Methods.Any(m => m.Name == "get_NetworkunitName"))
                {
                    var g = new MethodDefinition("get_NetworkunitName", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, mod.TypeSystem.String);
                    g.Body = new MethodBody(g);
                    var il = g.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, unitNameField);
                    il.Emit(OpCodes.Ret);
                    unit.Methods.Add(g);
                }
                var gpType = mod.GetType("GlobalPosition");
                var spField = unit.Fields.FirstOrDefault(f => f.Name == "startPosition");
                if (gpType != null && spField != null && !unit.Methods.Any(m => m.Name == "get_NetworkstartPosition"))
                {
                    var g = new MethodDefinition("get_NetworkstartPosition", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, gpType);
                    g.Body = new MethodBody(g);
                    var il = g.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, spField);
                    il.Emit(OpCodes.Ret);
                    unit.Methods.Add(g);
                }
                var srField = unit.Fields.FirstOrDefault(f => f.Name == "startRotation");
                var qType = mod.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.Quaternion");
                if (qType != null && srField != null && !unit.Methods.Any(m => m.Name == "get_NetworkstartRotation"))
                {
                    var g = new MethodDefinition("get_NetworkstartRotation", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, qType);
                    g.Body = new MethodBody(g);
                    var il = g.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, srField);
                    il.Emit(OpCodes.Ret);
                    unit.Methods.Add(g);
                }
                if (!unit.Methods.Any(m => m.Name == "DeregisterDamageable"))
                    unit.Methods.Add(MakeNoOpMethod("DeregisterDamageable", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("index", mod.TypeSystem.Int32)));
            }

            if (unitReg != null && unit != null && !unitReg.Methods.Any(m => m.Name == "RegisterCustomID"))
                unitReg.Methods.Add(MakeNoOpMethod("RegisterCustomID", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("id", mod.TypeSystem.String), ("unit", unit)));

            // 42. PlayerSettings.add_OnApplyOptions + DebugUI/GameAssets/SoundManager Preload
            if (ps != null && !ps.Methods.Any(m => m.Name == "add_OnApplyOptions"))
                ps.Methods.Add(MakeNoOpMethod("add_OnApplyOptions", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionRef)));

            if (uniTaskType != null && cancelTokenType != null)
            {
                foreach (var ptName in new[] { "DebugUI", "GameAssets", "SoundManager" })
                {
                    var pt = mod.GetType(ptName);
                    if (pt != null && !pt.Methods.Any(m => m.Name == "Preload"))
                    {
                        var pm = new MethodDefinition("Preload", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, uniTaskType);
                        pm.Parameters.Add(new ParameterDefinition("cancel", ParameterAttributes.None, cancelTokenType));
                        EmitDefaultReturn(pm, uniTaskType);
                        pt.Methods.Add(pm);
                    }
                }
            }

            // 43. Misc removed public methods (GroundVehicle, ImpactDetector, LevelInfo, MusicManager, Aircraft, RoadNetwork, ThemeManager)
            var gv = mod.GetType("GroundVehicle");
            if (gv != null && !gv.Methods.Any(m => m.Name == "SetHoldPosition"))
                gv.Methods.Add(MakeNoOpMethod("SetHoldPosition", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("hold", mod.TypeSystem.Boolean)));

            var impDet = mod.GetType("ImpactDetector");
            if (impDet != null && !impDet.Methods.Any(m => m.Name == "SetGLimit"))
                impDet.Methods.Add(MakeNoOpMethod("SetGLimit", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("gLimit", mod.TypeSystem.Single)));

            if (levelInfo != null)
            {
                if (!levelInfo.Methods.Any(m => m.Name == "SetWindSpeed"))
                    levelInfo.Methods.Add(MakeNoOpMethod("SetWindSpeed", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("speed", mod.TypeSystem.Single)));
                if (!levelInfo.Methods.Any(m => m.Name == "SetWindHeading"))
                    levelInfo.Methods.Add(MakeNoOpMethod("SetWindHeading", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("heading", mod.TypeSystem.Single)));
                if (!levelInfo.Methods.Any(m => m.Name == "UpdateReflectionProbe"))
                    levelInfo.Methods.Add(MakeNoOpMethod("UpdateReflectionProbe", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("force", mod.TypeSystem.Boolean)));
            }

            var musicMgr = mod.GetType("MusicManager");
            if (musicMgr != null && audioClipType != null && !musicMgr.Methods.Any(m => m.Name == "PlayMusic"))
                musicMgr.Methods.Add(MakeNoOpMethod("PlayMusic", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                    ("clip", audioClipType), ("loop", mod.TypeSystem.Boolean)));

            if (ac != null && vec3Type != null && !ac.Methods.Any(m => m.Name == "CalcCenterOfMass"))
            {
                var ccm = new MethodDefinition("CalcCenterOfMass", MethodAttributes.Public | MethodAttributes.HideBySig, vec3Type);
                EmitDefaultReturn(ccm, vec3Type);
                ac.Methods.Add(ccm);
            }

            if (roadNet != null && !roadNet.Methods.Any(m => m.Name == "TryGetNearestRoad"))
            {
                var roadType = mod.GetType("RoadPathfinding.Road");
                var gpType = mod.GetType("GlobalPosition");
                if (roadType != null && gpType != null)
                {
                    var tgnr = new MethodDefinition("TryGetNearestRoad", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Boolean);
                    tgnr.Parameters.Add(new ParameterDefinition("pos", ParameterAttributes.None, gpType));
                    tgnr.Parameters.Add(new ParameterDefinition("road", ParameterAttributes.Out, new ByReferenceType(roadType)));
                    tgnr.Body = new MethodBody(tgnr);
                    var il = tgnr.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stind_Ref);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    roadNet.Methods.Add(tgnr);
                }
            }

            if (tm != null)
            {
                if (!tm.Methods.Any(m => m.Name == "InitThemeManager" && m.Parameters.Count == 0))
                    tm.Methods.Add(MakeNoOpMethod("InitThemeManager", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void));
                if (!tm.Methods.Any(m => m.Name == "ApplyThemeGroupSettings" && m.Parameters.Count == 0))
                    tm.Methods.Add(MakeNoOpMethod("ApplyThemeGroupSettings", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void));
            }

            // 44. Legacy static events (CameraStateManager, CombatHUD, DynamicMap, MissionManager)
            var camMgr = mod.GetType("CameraStateManager");
            if (camMgr != null && unit != null)
            {
                var actUnit = new GenericInstanceType(actionOpenRef); actUnit.GenericArguments.Add(unit);
                foreach (var ev in new[] { "add_onFollowingUnitSet", "remove_onFollowingUnitSet" })
                    if (!camMgr.Methods.Any(m => m.Name == ev))
                        camMgr.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actUnit)));
            }

            if (combatHud != null)
            {
                foreach (var ev in new[] { "add_onSetTurretAuto", "remove_onSetTurretAuto" })
                    if (!combatHud.Methods.Any(m => m.Name == ev))
                        combatHud.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionRef)));
                if (ac != null)
                {
                    var actAc = new GenericInstanceType(actionOpenRef); actAc.GenericArguments.Add(ac);
                    foreach (var ev in new[] { "add_onSetAircraft", "remove_onSetAircraft" })
                        if (!combatHud.Methods.Any(m => m.Name == ev))
                            combatHud.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actAc)));
                }
            }

            var dynMap = mod.GetType("DynamicMap");
            if (dynMap != null)
            {
                foreach (var ev in new[] { "add_onShowTypesChanged", "remove_onShowTypesChanged" })
                    if (!dynMap.Methods.Any(m => m.Name == ev))
                        dynMap.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actionRef)));
            }

            var missionMgr = mod.GetType("MissionManager");
            var missionType = mod.GetType("NuclearOption.SavedMission.Mission");
            var objType = mod.GetType("NuclearOption.SavedMission.Objective");
            if (missionMgr != null)
            {
                if (missionType != null)
                {
                    var actM = new GenericInstanceType(actionOpenRef); actM.GenericArguments.Add(missionType);
                    foreach (var ev in new[] { "add_onMissionLoad", "remove_onMissionLoad", "add_OnEditorOrPickerMissionChanged", "remove_OnEditorOrPickerMissionChanged" })
                        if (!missionMgr.Methods.Any(m => m.Name == ev))
                            missionMgr.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actM)));
                }
                if (objType != null)
                {
                    var actO = new GenericInstanceType(actionOpenRef); actO.GenericArguments.Add(objType);
                    foreach (var ev in new[] { "add_onObjectiveStarted", "remove_onObjectiveStarted", "add_onObjectiveComplete", "remove_onObjectiveComplete" })
                        if (!missionMgr.Methods.Any(m => m.Name == ev))
                            missionMgr.Methods.Add(MakeNoOpMethod(ev, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void, ("value", actO)));
                }
            }

            // 45. MountedCargo methods
            if (mountedCargoType != null)
            {
                if (!mountedCargoType.Methods.Any(m => m.Name == "GetMass"))
                {
                    var gm = new MethodDefinition("GetMass", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Single);
                    EmitDefaultReturn(gm, mod.TypeSystem.Single);
                    mountedCargoType.Methods.Add(gm);
                }
                if (!mountedCargoType.Methods.Any(m => m.Name == "GetAmmoLoaded"))
                {
                    var ga = new MethodDefinition("GetAmmoLoaded", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Int32);
                    EmitDefaultReturn(ga, mod.TypeSystem.Int32);
                    mountedCargoType.Methods.Add(ga);
                }
                if (!mountedCargoType.Methods.Any(m => m.Name == "GetAmmoTotal"))
                {
                    var gat = new MethodDefinition("GetAmmoTotal", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Int32);
                    EmitDefaultReturn(gat, mod.TypeSystem.Int32);
                    mountedCargoType.Methods.Add(gat);
                }
                if (unit != null && !mountedCargoType.Methods.Any(m => m.Name == "GetUnit"))
                {
                    var gu = new MethodDefinition("GetUnit", MethodAttributes.Public | MethodAttributes.HideBySig, unit);
                    EmitDefaultReturn(gu, unit);
                    mountedCargoType.Methods.Add(gu);
                }
                if (vec3Type != null && !mountedCargoType.Methods.Any(m => m.Name == "Detach"))
                    mountedCargoType.Methods.Add(MakeNoOpMethod("Detach", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                        ("velocity", vec3Type), ("angularVelocity", vec3Type)));
                var wsType = mod.GetType("WeaponStation");
                if (wsType != null && !mountedCargoType.Methods.Any(m => m.Name == "Rearm"))
                    mountedCargoType.Methods.Add(MakeNoOpMethod("Rearm", MethodAttributes.Public | MethodAttributes.HideBySig, mod.TypeSystem.Void,
                        ("amount", mod.TypeSystem.Int32), ("station", wsType)));
            }
        }
    }
}
