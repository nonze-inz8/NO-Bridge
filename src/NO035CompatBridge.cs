using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace NO035Compat
{
    [BepInPlugin(GUID, "NO 0.35 Compat Bridge", VERSION)]
    public class CompatBridgePlugin : BaseUnityPlugin
    {
        public const string GUID = "nonze.no035compat";
        public const string VERSION = "2.2.4";

        static class CompatLog
        {
            static readonly object LockObj = new object();
            static StreamWriter writer;
            static readonly Dictionary<string, int> swallowedCounts = new Dictionary<string, int>();

            public static void Init()
            {
                try
                {
                    string path = Path.Combine(Paths.BepInExRootPath, "NO035Compat.log");
                    writer = new StreamWriter(path, false, System.Text.Encoding.UTF8) { AutoFlush = true };
                    Info($"=== NO 0.35 Compat Bridge {VERSION} | Unity {Application.unityVersion} | {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
                }
                catch { }
            }

            public static void Info(string msg)
            {
                if (writer == null) return;
                lock (LockObj)
                {
                    try { writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] [INFO] {msg}"); } catch { }
                }
            }

            public static void Warn(string msg)
            {
                if (writer == null) return;
                lock (LockObj)
                {
                    try { writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] [WARN] {msg}"); } catch { }
                }
            }

            public static void RecordSwallowed(MethodBase method, Exception ex)
            {
                if (ex == null) return;
                string site = method != null ? $"{method.DeclaringType?.Name}.{method.Name}" : "Unknown";
                string key = $"{site} ({ex.GetType().Name})";
                bool isFirst = false;
                lock (LockObj)
                {
                    if (!swallowedCounts.TryGetValue(key, out int count))
                    {
                        swallowedCounts[key] = 1;
                        isFirst = true;
                    }
                    else
                    {
                        swallowedCounts[key] = count + 1;
                    }
                }
                if (isFirst)
                    Warn($"Swallowed first {key}: {ex.Message}");
            }

            public static void FlushSummary()
            {
                if (writer == null) return;
                lock (LockObj)
                {
                    try
                    {
                        writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] === Session Summary ({swallowedCounts.Count} unique guarded sites) ===");
                        foreach (var kv in swallowedCounts)
                            writer.WriteLine($"  {kv.Value,6}x  {kv.Key}");
                        writer.Flush();
                        writer.Dispose();
                        writer = null;
                    }
                    catch { }
                }
            }
        }

        static ManualLogSource Log;
        static Harmony harmonyInstance;
        static bool latePatched;
        static FieldInfo weaponsField;
        static FieldInfo runtimeMountsField;
        static FieldInfo loadoutsField;
        static MethodInfo bpHoldPostfix;

        static FieldInfo assetRefNameField;
        static FieldInfo assetRefTypeField;

        static readonly HashSet<int> fixedRenderTextures = new HashSet<int>();
        static readonly Regex RxStandardLoadoutWeapon = new Regex(@"^StandardLoadouts\[(\d+)\]\.loadout\.weapons\[(\d+)\]$", RegexOptions.Compiled);
        static readonly Regex RxLegacyLoadoutWeapon = new Regex(@"^loadouts\[(\d+)\]\.weapons\[(\d+)\]$", RegexOptions.Compiled);
        static readonly Regex RxDefaultPlayerLoadoutWeapon = new Regex(@"^DefaultPlayerLoadout\.weapons\[(\d+)\]$", RegexOptions.Compiled);

        static Shader cachedUrpLit;
        static Shader cachedParticlesUnlit;
        static Material[] cachedMaterials;
        static AudioClip[] cachedAudioClips;
        static PhysicsMaterial[] cachedPhysicsMaterials;
        static Dictionary<string, Material> matMap;
        static Dictionary<string, AudioClip> clipMap;
        static Dictionary<string, PhysicsMaterial> physMatMap;
        static Texture2D cachedClearTex;
        static bool vanillaAssetsHarvested;
        static readonly HashSet<Shader> vanillaGlassShaders = new HashSet<Shader>();
        static Material donorCanopyExtMat;
        static Material donorCanopyIntMat;
        static GameObject donorTacScreenUIPrefab;

        // Cockpit & BootHandler field caches
        static FieldInfo cockpitAircraftField;
        static FieldInfo cockpitTacPrefabField;
        static FieldInfo tsaRegisteredField;
        static FieldInfo tsaSourceField;
        static FieldInfo lsAircraftField;
        static FieldInfo acCockpitRenderers;
        static readonly HashSet<string> loggedDefaultLoadouts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static bool loggedBootAudioFallback;

        // Donor audio clips
        static AudioClip donorJetExtSpool;
        static AudioClip donorJetIntSpool;
        static AudioClip donorJetIntakeClip;
        static AudioClip donorAbExt;
        static AudioClip donorAbInt;
        static AudioClip donorTurbineClip;
        static AudioClip donorMissileClip;
        static AudioMixerGroup donorMixerGroup;

        // RotorShaft field cache
        static RotorShaft donorRotor;
        static FieldInfo rsTorqueLimit;
        static FieldInfo rsNominalPower;
        static FieldInfo rsNominalRPM;
        static FieldInfo rsFrameSamples;
        static FieldInfo rsRadialSamples;
        static FieldInfo rsMaxInputRate;
        static FieldInfo rsVrsThreshold;
        static FieldInfo rsVrsStrength;
        static FieldInfo rsShaftFriction;
        static FieldInfo rsExtSound;
        static FieldInfo rsIntSound;

        // TurbineEngine curve fields
        static FieldInfo tePowerAltCurve;
        static FieldInfo teMaxPower;
        static FieldInfo teAltAdjMaxPower;

        // UnitPart.attachInfo / Strength
        static FieldInfo upAttachInfo;
        static FieldInfo aiStrength;

        // Cached engine audio FieldInfos (populated once)
        static bool engineFieldsCached;
        static FieldInfo tjExtSpool, tjIntSpool, tjSpoolSrc, tjIntakeSrc, tjVol, tjBaseP, tjRangeP;
        static FieldInfo tfExtSpool, tfIntSpool, tfSpoolSrc, tfIntakeSrc, tfVol, tfBaseP, tfRangeP;
        static FieldInfo teAudioField;
        static Type abNestedType;
        static FieldInfo abExtField, abIntField, abVolField, abSourceField, abDistantField;
        static FieldInfo[] jnInstanceFields;
        static FieldInfo mslFlightSound;

        void Awake()
        {
            Log = Logger;
            CompatLog.Init();
            weaponsField = AccessTools.Field(typeof(Loadout), "weapons");
            runtimeMountsField = AccessTools.Field(typeof(Loadout), "runtimeMounts");
            loadoutsField = AccessTools.Field(typeof(AircraftParameters), "loadouts");

            if (weaponsField == null)
            {
                Log.LogWarning("Loadout.weapons field not found! Make sure NO035CompatPatcher.dll is in BepInEx/patchers.");
                return;
            }

            var h = new Harmony(GUID);
            harmonyInstance = h;
            var getMounts = AccessTools.PropertyGetter(typeof(Loadout), "mounts");
            if (getMounts != null)
                h.Patch(getMounts, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(GetMountsPrefix)));

            var clone = AccessTools.Method(typeof(Loadout), "Clone", Type.EmptyTypes);
            if (clone != null)
                h.Patch(clone, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(ClonePostfix)));

            var finishLoad = AccessTools.Method(typeof(Encyclopedia), "FinishLoad", new[] { typeof(CancellationToken) });
            if (finishLoad != null)
                h.Patch(finishLoad, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(FinishLoadPostfix)));

            var afterLoad = AccessTools.Method(typeof(Encyclopedia), "AfterLoad", Type.EmptyTypes);
            if (afterLoad != null)
                h.Patch(afterLoad, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(AfterLoadPostfix)) { priority = Priority.Last });

            var loadPrefab = AccessTools.Method(typeof(ResourcesAsyncLoader), "LoadPrefab", new[] { typeof(string), typeof(CancellationToken), typeof(Action<GameObject>) });
            if (loadPrefab != null)
                h.Patch(loadPrefab, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(LoadPrefabPrefix)));

            var aircraftAwake = AccessTools.Method(typeof(Aircraft), "Awake");
            if (aircraftAwake != null)
                h.Patch(aircraftAwake, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(AircraftAwakePostfix)));

            var rotorAwake = AccessTools.Method(typeof(RotorShaft), "Awake");
            if (rotorAwake != null)
                h.Patch(rotorAwake, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(RotorShaftAwakePrefix)));

            var missileAwake = AccessTools.Method(typeof(Missile), "Awake");
            if (missileAwake != null)
                h.Patch(missileAwake, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(MissileAwakePostfix)));

            var teOnEnable = AccessTools.Method(typeof(TurbineEngine), "OnEnable");
            if (teOnEnable != null)
                h.Patch(teOnEnable, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(TurbineEngineFixCurvePrefix)));

            var teEvalPower = AccessTools.Method(typeof(TurbineEngine), "EvaluateMaxPower");
            if (teEvalPower != null)
                h.Patch(teEvalPower, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(TurbineEngineFixCurvePrefix)));

            lsAircraftField = AccessTools.Field(typeof(LoadoutSelector), "aircraft");
            var lsLoadDefaults = AccessTools.Method(typeof(LoadoutSelector), "LoadDefaults");
            if (lsLoadDefaults != null)
                h.Patch(lsLoadDefaults, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(LoadoutSelectorLoadDefaultsPrefix)));

            var getRandStd = AccessTools.Method(typeof(AircraftParameters), "GetRandomStandardLoadout");
            if (getRandStd != null)
                h.Patch(getRandStd, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(GetRandomStandardLoadoutPrefix)));

            var initWm = AccessTools.Method(typeof(WeaponManager), "InitializeWeaponManager");
            if (initWm != null)
                h.Patch(initWm, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(InitializeWeaponManagerPrefix)));

            cockpitAircraftField = AccessTools.Field(typeof(Cockpit), "aircraft");
            cockpitTacPrefabField = AccessTools.Field(typeof(Cockpit), "tacScreenUIPrefab");
            acCockpitRenderers = AccessTools.Field(typeof(Aircraft), "cockpitRenderers");
            tsaRegisteredField = AccessTools.Field(typeof(TacScreenAudioSource), "registeredAudioSource");
            tsaSourceField = AccessTools.Field(typeof(TacScreenAudioSource), "source");

            var cockpitInit = AccessTools.Method(typeof(Cockpit), "Cockpit_OnAircraftInitialize");
            if (cockpitInit != null)
                h.Patch(cockpitInit, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(CockpitInitPrefix)));

            var bootStart = AccessTools.Method(typeof(BootHandler), "Start");
            if (bootStart != null)
                h.Patch(bootStart, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(BootHandlerStartPrefix)));

            // Runtime NRE guards for legacy 0.34 / Blueprinter aircraft prefabs on Unity 6 (0.35)
            var nreFin = new HarmonyMethod(typeof(CompatBridgePlugin), nameof(SwallowNre));
            TryPatchFinalizer(h, typeof(Aircraft), "UpdateAudio", nreFin);
            TryPatchFinalizer(h, typeof(Aircraft), "SetCockpitSounds", nreFin);
            TryPatchFinalizer(h, typeof(Turbofan), "SetCockpitSounds", nreFin);
            TryPatchFinalizer(h, typeof(Turbofan), "Animate", nreFin);
            TryPatchFinalizer(h, typeof(Turbojet), "SetCockpitSounds", nreFin);
            TryPatchFinalizer(h, typeof(Turbojet), "Animate", nreFin);
            TryPatchFinalizer(h, typeof(AeroPart), "SetHingeJoint", nreFin);
            TryPatchFinalizer(h, typeof(AeroPart), "CheckAttachment", nreFin);
            TryPatchFinalizer(h, typeof(AircraftSelectionMenu), "Update", nreFin);
            TryPatchFinalizer(h, typeof(AircraftSelectionMenu), "OnDestroy", nreFin);
            TryPatchFinalizer(h, typeof(CockpitWarningLights), "Update", nreFin);
            TryPatchFinalizer(h, typeof(JetNozzle), "AudioEffects", nreFin);
            TryPatchFinalizer(h, typeof(StatusGauges), "Refresh", nreFin);
            TryPatchFinalizer(h, typeof(FuelTank), "FixedUpdate", nreFin);
            TryPatchFinalizer(h, typeof(Aircraft), "LocalSimFixedUpdate", nreFin);
            TryPatchFinalizer(h, typeof(Rearmer), "Awake", nreFin);
            TryPatchFinalizer(h, typeof(UnitPart), "ModifyMass", nreFin);
            TryPatchFinalizer(h, typeof(UnitPart), "Awake", nreFin);
            TryPatchFinalizer(h, typeof(SetGlobalParticles), "Start", nreFin);
            TryPatchFinalizer(h, typeof(Turret), "FixedUpdate", nreFin);
            TryPatchFinalizer(h, typeof(Turret), "Awake", nreFin);
            TryPatchFinalizer(h, typeof(Repairer), "Awake", nreFin);
            TryPatchFinalizer(h, typeof(LoadoutSelector), "LoadDefaults", nreFin);

            var slowUpdateExt = AccessTools.TypeByName("SlowUpdateExtensions");
            if (slowUpdateExt != null)
            {
                var methods = slowUpdateExt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                for (int i = 0; i < methods.Length; i++)
                    if (methods[i].Name == "StartSlowUpdateDelayed")
                        try { h.Patch(methods[i], finalizer: nreFin); } catch { }
            }

            var afterburnerType = typeof(JetNozzle).GetNestedType("Afterburner", BindingFlags.Public | BindingFlags.NonPublic);
            if (afterburnerType != null)
                TryPatchFinalizer(h, afterburnerType, "Run", nreFin);

            var downwashSourceType = typeof(Downwash).GetNestedType("DownwashSource", BindingFlags.Public | BindingFlags.NonPublic);
            if (downwashSourceType != null)
                TryPatchFinalizer(h, downwashSourceType, "GetSurfaceContact", nreFin);

            var steamMgr = AccessTools.TypeByName("SteamManager");
            if (steamMgr != null)
                TryPatchFinalizer(h, steamMgr, "CheckInit", new HarmonyMethod(typeof(CompatBridgePlugin), nameof(SwallowAlreadyInitialized)));

            // Blueprinter patches
            var mpsType = AccessTools.TypeByName("Blueprinter.MemberPathSetter");
            if (mpsType != null)
            {
                var tryApply = AccessTools.Method(mpsType, "TryApply", new[] { typeof(object), typeof(string), typeof(object) });
                if (tryApply != null)
                    h.Patch(tryApply, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(MemberPathTryApplyPrefix)));
            }

            var rarType = AccessTools.TypeByName("Blueprinter.ResourcesAssetResolver");
            var assetRefType = AccessTools.TypeByName("Blueprinter.AssetRef");
            if (rarType != null && assetRefType != null)
            {
                assetRefNameField = AccessTools.Field(assetRefType, "name");
                assetRefTypeField = AccessTools.Field(assetRefType, "type");

                var resolveType = AccessTools.Method(rarType, "ResolveType", new[] { typeof(string) });
                if (resolveType != null)
                    h.Patch(resolveType, prefix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(ResolveTypePrefix)));

                var resolveGameAsset = AccessTools.Method(rarType, "ResolveGameAsset", new[] { assetRefType, typeof(bool), typeof(bool).MakeByRefType() });
                if (resolveGameAsset != null)
                    h.Patch(resolveGameAsset, postfix: new HarmonyMethod(typeof(CompatBridgePlugin), nameof(ResolveGameAssetPostfix)));
            }

            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;

            Log.LogInfo("NO 0.35 Compat Bridge 2.2.4 active (0.34<->0.35 Complete Compat + Clean Modded Glass + Loadouts + BootScreen + NO035Compat.log)");
            CompatLog.Info("Core Harmony patches installed.");
        }

        void OnDestroy()
        {
            CompatLog.FlushSummary();
        }

        void Start()
        {
            if (latePatched || harmonyInstance == null) return;
            latePatched = true;

            var nreFin = new HarmonyMethod(typeof(CompatBridgePlugin), nameof(SwallowNre));
            var anyFin = new HarmonyMethod(typeof(CompatBridgePlugin), nameof(SwallowAny));

            var karCamStab = AccessTools.TypeByName("Blueprinter.Kar.Components.CameraStabilizer");
            if (karCamStab != null)
                TryPatchFinalizer(harmonyInstance, karCamStab, "LateUpdate", nreFin);

            var karWheelEng = AccessTools.TypeByName("Blueprinter.Kar.WheelEngine");
            if (karWheelEng != null)
                TryPatchFinalizer(harmonyInstance, karWheelEng, "Update", nreFin);

            var boteHudMarker = AccessTools.TypeByName("BoscaliOceanTrainingExercise.UI.CombatHUD_CreateMarkerPatch");
            if (boteHudMarker != null)
                TryPatchFinalizer(harmonyInstance, boteHudMarker, "Prefix", nreFin);

            var saraamLoader = AccessTools.TypeByName("SARAAM1_Mod.SARAAM1Loader");
            if (saraamLoader != null)
                TryPatchFinalizer(harmonyInstance, saraamLoader, "ApplyWeaponMounts", anyFin);

            var saraamPatch = AccessTools.TypeByName("SARAAM1_Mod.SARAAM1BPPatch");
            if (saraamPatch != null)
                TryPatchFinalizer(harmonyInstance, saraamPatch, "PostFix", anyFin);

            var kinzhalPlugin = AccessTools.TypeByName("Kinzhal.Plugin");
            if (kinzhalPlugin != null)
                TryPatchFinalizer(harmonyInstance, kinzhalPlugin, "Update", nreFin);

            var f117Plugin = AccessTools.TypeByName("Blacknight2u.F117Nighthawk.Plugin");
            if (f117Plugin != null)
                TryPatchFinalizer(harmonyInstance, f117Plugin, "EnforceFixedJammer", nreFin);

            var a19jPlugin = AccessTools.TypeByName("A19JConversion.A19JPlugin");
            if (a19jPlugin != null)
                TryPatchFinalizer(harmonyInstance, a19jPlugin, "CopyAudio", nreFin);

            var aryxNuke = AccessTools.TypeByName("AryxWeaponryExpansion.MegatonShockwaveTranspilation");
            if (aryxNuke != null)
                TryPatchFinalizer(harmonyInstance, aryxNuke, "InitializeCustomOrFindVanilla", nreFin);

            CompatLog.Info("Late third-party mod guards installed.");
        }

        static void TryPatchFinalizer(Harmony h, Type t, string methodName, HarmonyMethod finalizer)
        {
            try
            {
                var m = AccessTools.Method(t, methodName);
                if (m != null) h.Patch(m, finalizer: finalizer);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"Guard patch {t.Name}.{methodName} failed: {e.Message}");
                CompatLog.Warn($"Guard patch {t.Name}.{methodName} failed: {e.Message}");
            }
        }

        static Exception SwallowNre(Exception __exception, MethodBase __originalMethod)
        {
            if (__exception is NullReferenceException)
            {
                CompatLog.RecordSwallowed(__originalMethod, __exception);
                return null;
            }
            return __exception;
        }

        static Exception SwallowAny(Exception __exception, MethodBase __originalMethod)
        {
            if (__exception != null)
                CompatLog.RecordSwallowed(__originalMethod, __exception);
            return null;
        }

        static Exception SwallowAlreadyInitialized(Exception __exception) =>
            __exception != null && __exception.Message != null && __exception.Message.IndexOf("already initialized", StringComparison.OrdinalIgnoreCase) >= 0
                ? null
                : __exception;

        // --- 1. RenderGraph RenderTexture Fix ---

        static void OnBeginContextRendering(ScriptableRenderContext ctx, List<Camera> cameras)
        {
            if (cameras == null) return;
            for (int i = 0; i < cameras.Count; i++)
                FixCameraTargetTexture(cameras[i]);
        }

        static void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            FixCameraTargetTexture(cam);
        }

        static void FixCameraTargetTexture(Camera cam)
        {
            if (cam == null) return;
            var rt = cam.targetTexture;
            if (rt == null) return;

            int maxW = Screen.width > 0 ? Screen.width : 1920;
            int maxH = Screen.height > 0 ? Screen.height : 1080;
            bool needsDepth = rt.depthStencilFormat == GraphicsFormat.None;
            bool needsResize = rt.width > maxW || rt.height > maxH;

            if (!needsDepth && !needsResize) return;

            int id = rt.GetInstanceID();
            if (fixedRenderTextures.Contains(id)) return;
            fixedRenderTextures.Add(id);

            int oldW = rt.width;
            int oldH = rt.height;
            int newW = oldW;
            int newH = oldH;
            if (needsResize)
            {
                float scale = Math.Min((float)maxW / oldW, (float)maxH / oldH);
                newW = Math.Max(64, ((int)(oldW * scale)) & ~7);
                newH = Math.Max(64, ((int)(oldH * scale)) & ~7);
            }

            try
            {
                if (RenderTexture.active == rt)
                    RenderTexture.active = null;
                rt.Release();
                if (needsDepth)
                    rt.depthStencilFormat = GraphicsFormat.D24_UNorm_S8_UInt;
                if (needsResize)
                {
                    rt.width = newW;
                    rt.height = newH;
                }
                rt.Create();
                string msg = $"Fixed RenderTexture '{rt.name}' ({oldW}x{oldH} -> {newW}x{newH}, depth={rt.depthStencilFormat}) for RenderGraph";
                Log?.LogInfo(msg);
                CompatLog.Info(msg);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"Failed to fix RenderTexture '{rt.name}': {e.Message}");
            }
        }

        // --- 2. Aircraft Canopy & Broken Shader Fix ---

        static readonly HashSet<string> VanillaAircraftExactNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CI-22", "CI-22 Cricket", "Cricket", "COIN",
            "T/A-30", "T/A-30 Compass", "Compass", "Trainer",
            "SAH-46", "SAH-46 Chicane", "Chicane", "AttackHelo",
            "FS-12", "FS-12 Revoker", "Revoker", "Fighter1",
            "FS-20", "FS-20 Vortex", "Vortex", "SmallFighter",
            "KR-67", "KR-67 Ifrit", "Ifrit", "Multirole1",
            "A-19", "A-19 Brawler", "Brawler", "CAS1",
            "VL-49", "VL-49 Tarantula", "Tarantula", "QuadTiltrotor",
            "EW-25", "EW-25 Medusa", "Medusa", "EW1",
            "SFB-81", "SFB-81 Darkreach", "Darkreach", "Bomber",
            "UH-90", "UH-90 Ibis", "Ibis", "UtilityHelo"
        };

        static bool IsVanillaAircraftName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string clean = name.Replace("(Clone)", "").Trim();
            return VanillaAircraftExactNames.Contains(clean);
        }

        static void AircraftAwakePostfix(Aircraft __instance)
        {
            if (__instance == null) return;
            try
            {
                EnsureDonorAudioHarvested();
                var renderers = __instance.GetComponentsInChildren<Renderer>(true);
                if (renderers == null) return;

                if (cachedUrpLit == null)
                    cachedUrpLit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                if (cachedUrpLit == null) return;

                bool isVanilla = IsVanillaAircraftName(__instance.name) ||
                                 (__instance.definition != null && IsVanillaAircraftName(__instance.definition.unitName));

                HashSet<Renderer> cockpitRenSet = null;
                if (!isVanilla && acCockpitRenderers != null)
                {
                    var cRens = acCockpitRenderers.GetValue(__instance) as Renderer[];
                    if (cRens != null && cRens.Length > 0)
                        cockpitRenSet = new HashSet<Renderer>(cRens);
                }

                int fixedCount = 0;
                for (int r = 0; r < renderers.Length; r++)
                {
                    var ren = renderers[r];
                    if (ren == null) continue;
                    var mats = ren.sharedMaterials;
                    if (mats == null) continue;

                    bool matsModified = false;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        var mat = mats[m];
                        if (mat == null) continue;
                        var sh = mat.shader;
                        bool isBroken = sh == null || !sh.isSupported ||
                                        sh.name == "Hidden/InternalErrorShader" ||
                                        sh.name.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0;

                        string matName = mat.name ?? "";
                        string shName = sh != null ? (sh.name ?? "") : "";
                        bool isOpaqueMat = ContainsAny(matName, "frame", "metal", "fuselage", "hull", "body", "wing", "panel", "skin", "paint", "livery", "cockpit_int");
                        bool hasGlassName = ContainsAny(matName, "canopy", "glass", "windshield", "windscreen", "visor", "plexiglass", "acrylic", "hudglass") ||
                                            ContainsAny(shName, "canopy", "glass", "windshield", "windscreen", "visor", "plexiglass", "acrylic", "hudglass");
                        bool isGlass = !isOpaqueMat && hasGlassName && (isBroken || mat.renderQueue >= 2500 || ContainsAny(shName, "canopy", "glass"));

                        if (isVanilla && isGlass)
                            continue;

                        if (!isVanilla && isGlass)
                        {
                            bool isInteriorGlass = (cockpitRenSet != null && cockpitRenSet.Contains(ren)) ||
                                                   ContainsAny(matName, "_int", "interior", "inside", "hudglass") ||
                                                   ContainsAny(ren.name ?? "", "_int", "interior", "cockpit");

                            var inst = new Material(cachedUrpLit);
                            inst.name = matName + "_NO035Glass";
                            inst.SetFloat("_Surface", 1f);
                            inst.SetFloat("_Blend", 0f);
                            inst.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                            inst.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                            inst.SetFloat("_ZWrite", 0f);
                            inst.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                            inst.renderQueue = 3000;
                            inst.SetTexture("_BaseMap", Texture2D.whiteTexture);

                            if (isInteriorGlass)
                            {
                                var c = new Color(0.80f, 0.90f, 1.0f, 0.04f);
                                inst.SetColor("_BaseColor", c);
                                inst.SetFloat("_Smoothness", 0.25f);
                                inst.SetFloat("_Metallic", 0f);
                                inst.SetFloat("_EnvironmentReflections", 0f);
                                inst.SetFloat("_SpecularHighlights", 0f);
                                inst.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
                                inst.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
                            }
                            else
                            {
                                var c = new Color(0.32f, 0.44f, 0.54f, 0.30f);
                                inst.SetColor("_BaseColor", c);
                                inst.SetFloat("_Smoothness", 0.88f);
                                inst.SetFloat("_Metallic", 0.08f);
                                inst.SetFloat("_EnvironmentReflections", 1f);
                                inst.SetFloat("_SpecularHighlights", 1f);
                                inst.DisableKeyword("_SPECULARHIGHLIGHTS_OFF");
                                inst.DisableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
                            }

                            mats[m] = inst;
                            matsModified = true;
                            fixedCount++;
                            continue;
                        }

                        if (isBroken)
                        {
                            Texture tex = null;
                            if (mat.HasProperty("_BaseMap")) tex = mat.GetTexture("_BaseMap");
                            if (tex == null && mat.HasProperty("_MainTex")) tex = mat.GetTexture("_MainTex");

                            Color col = Color.white;
                            if (mat.HasProperty("_BaseColor")) col = mat.GetColor("_BaseColor");
                            else if (mat.HasProperty("_Color")) col = mat.GetColor("_Color");

                            mat.shader = cachedUrpLit;
                            if (tex != null && mat.HasProperty("_BaseMap"))
                                mat.SetTexture("_BaseMap", tex);
                            if (mat.HasProperty("_BaseColor"))
                                mat.SetColor("_BaseColor", col);
                            fixedCount++;
                        }
                    }

                    if (matsModified)
                        ren.sharedMaterials = mats;
                }
                if (fixedCount > 0)
                {
                    string msg = $"Fixed {fixedCount} broken/glass shader material(s) on '{__instance.name}'";
                    Log?.LogInfo(msg);
                    CompatLog.Info(msg);
                }

                RepairUnitPartStrength(__instance);
                EnsureAircraftEngineAudio(__instance);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"AircraftAwakePostfix shader fix error: {e.Message}");
            }
        }

        static void RepairUnitPartStrength(Aircraft ac)
        {
            if (ac == null) return;
            if (upAttachInfo == null) upAttachInfo = AccessTools.Field(typeof(UnitPart), "attachInfo");
            if (aiStrength == null)
            {
                var aiType = typeof(UnitPart).GetNestedType("AttachInfo", BindingFlags.Public | BindingFlags.NonPublic);
                if (aiType != null) aiStrength = AccessTools.Field(aiType, "Strength");
            }
            if (upAttachInfo == null || aiStrength == null) return;

            var parts = ac.GetComponentsInChildren<UnitPart>(true);
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p == null) continue;
                object boxed = upAttachInfo.GetValue(p);
                if (boxed == null) continue;
                float s = (float)aiStrength.GetValue(boxed);
                if (s <= 0f)
                {
                    aiStrength.SetValue(boxed, 50000f);
                    upAttachInfo.SetValue(p, boxed);
                }
            }
        }

        static void TurbineEngineFixCurvePrefix(TurbineEngine __instance)
        {
            if (__instance == null) return;
            try
            {
                if (tePowerAltCurve == null)
                {
                    tePowerAltCurve = AccessTools.Field(typeof(TurbineEngine), "powerAltitudeCurve");
                    teMaxPower = AccessTools.Field(typeof(TurbineEngine), "maxPower");
                    teAltAdjMaxPower = AccessTools.Field(typeof(TurbineEngine), "altAdjustedMaxPower");
                }
                if (tePowerAltCurve == null) return;
                var curve = tePowerAltCurve.GetValue(__instance) as AnimationCurve;
                if (curve == null || curve.length == 0)
                {
                    tePowerAltCurve.SetValue(__instance, AnimationCurve.Linear(0f, 1f, 15f, 0.2f));
                    if (teMaxPower != null && teAltAdjMaxPower != null)
                        teAltAdjMaxPower.SetValue(__instance, teMaxPower.GetValue(__instance));
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning($"TurbineEngineFixCurvePrefix error: {e.Message}");
            }
        }

        static void EnsureRotorFieldsCached()
        {
            if (rsTorqueLimit != null) return;
            var t = typeof(RotorShaft);
            rsTorqueLimit = AccessTools.Field(t, "torqueLimit");
            rsNominalPower = AccessTools.Field(t, "nominalPower");
            rsNominalRPM = AccessTools.Field(t, "nominalRPM");
            rsFrameSamples = AccessTools.Field(t, "frameSamples");
            rsRadialSamples = AccessTools.Field(t, "radialSamples");
            rsMaxInputRate = AccessTools.Field(t, "maxInputRate");
            rsVrsThreshold = AccessTools.Field(t, "VRSThreshold");
            rsVrsStrength = AccessTools.Field(t, "VRSStrength");
            rsShaftFriction = AccessTools.Field(t, "shaftFriction");
            rsExtSound = AccessTools.Field(t, "exteriorSound");
            rsIntSound = AccessTools.Field(t, "interiorSound");
        }

        static void FindDonorRotor()
        {
            if (donorRotor != null) return;
            EnsureRotorFieldsCached();
            if (Encyclopedia.i == null || Encyclopedia.i.aircraft == null) return;
            for (int i = 0; i < Encyclopedia.i.aircraft.Count; i++)
            {
                var def = Encyclopedia.i.aircraft[i];
                if (def == null || def.unitPrefab == null) continue;
                var rs = def.unitPrefab.GetComponentInChildren<RotorShaft>(true);
                if (rs == null) continue;
                float tl = rsTorqueLimit != null ? (float)rsTorqueLimit.GetValue(rs) : 0f;
                float nr = rsNominalRPM != null ? (float)rsNominalRPM.GetValue(rs) : 0f;
                if (tl > 0f && nr > 0f)
                {
                    donorRotor = rs;
                    break;
                }
            }
        }

        static void RotorShaftAwakePrefix(RotorShaft __instance)
        {
            if (__instance == null) return;
            try
            {
                EnsureRotorFieldsCached();
                float curTorque = rsTorqueLimit != null ? (float)rsTorqueLimit.GetValue(__instance) : 1f;
                float curRpm = rsNominalRPM != null ? (float)rsNominalRPM.GetValue(__instance) : 1f;
                int curFrames = rsFrameSamples != null ? (int)rsFrameSamples.GetValue(__instance) : 1;
                if (curTorque > 0f && curRpm > 0f && curFrames > 0) return;

                FindDonorRotor();
                CopyFloatIfZero(rsTorqueLimit, __instance, donorRotor, 18000f);
                CopyFloatIfZero(rsNominalPower, __instance, donorRotor, 1800f);
                CopyFloatIfZero(rsNominalRPM, __instance, donorRotor, 320f);
                CopyIntIfZero(rsFrameSamples, __instance, donorRotor, 4);
                CopyIntIfZero(rsRadialSamples, __instance, donorRotor, 6);
                CopyFloatIfZero(rsMaxInputRate, __instance, donorRotor, 2.5f);
                CopyFloatIfZero(rsVrsThreshold, __instance, donorRotor, 4.5f);
                CopyFloatIfZero(rsVrsStrength, __instance, donorRotor, 0.6f);
                CopyFloatIfZero(rsShaftFriction, __instance, donorRotor, 25f);

                if (donorRotor != null)
                {
                    if (rsExtSound != null && rsExtSound.GetValue(__instance) == null)
                        rsExtSound.SetValue(__instance, rsExtSound.GetValue(donorRotor));
                    if (rsIntSound != null && rsIntSound.GetValue(__instance) == null)
                        rsIntSound.SetValue(__instance, rsIntSound.GetValue(donorRotor));
                }
                string rMsg = $"Patched 0.34 RotorShaft '{__instance.name}' with 0.35 rotor physics parameters";
                Log?.LogInfo(rMsg);
                CompatLog.Info(rMsg);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"RotorShaftAwakePrefix error: {e.Message}");
            }
        }

        static void CopyFloatIfZero(FieldInfo fi, object target, object donor, float fallback)
        {
            if (fi == null) return;
            float cur = (float)fi.GetValue(target);
            if (cur > 0f) return;
            float val = donor != null ? (float)fi.GetValue(donor) : 0f;
            fi.SetValue(target, val > 0f ? val : fallback);
        }

        static void CopyIntIfZero(FieldInfo fi, object target, object donor, int fallback)
        {
            if (fi == null) return;
            int cur = (int)fi.GetValue(target);
            if (cur > 0) return;
            int val = donor != null ? (int)fi.GetValue(donor) : 0;
            fi.SetValue(target, val > 0 ? val : fallback);
        }

        static void EnsureEngineFieldCache()
        {
            if (engineFieldsCached) return;
            engineFieldsCached = true;

            tjExtSpool  = AccessTools.Field(typeof(Turbojet), "exteriorSpoolSound");
            tjIntSpool  = AccessTools.Field(typeof(Turbojet), "interiorSpoolSound");
            tjSpoolSrc  = AccessTools.Field(typeof(Turbojet), "turbineSpoolAudio");
            tjIntakeSrc = AccessTools.Field(typeof(Turbojet), "turbineIntakeAudio");
            tjVol       = AccessTools.Field(typeof(Turbojet), "turbineAudioVolume");
            tjBaseP     = AccessTools.Field(typeof(Turbojet), "turbineAudioBasePitch");
            tjRangeP    = AccessTools.Field(typeof(Turbojet), "turbineAudioPitchRange");

            tfExtSpool  = AccessTools.Field(typeof(Turbofan), "exteriorSpoolSound");
            tfIntSpool  = AccessTools.Field(typeof(Turbofan), "interiorSpoolSound");
            tfSpoolSrc  = AccessTools.Field(typeof(Turbofan), "turbineSpoolAudio");
            tfIntakeSrc = AccessTools.Field(typeof(Turbofan), "turbineIntakeAudio");
            tfVol       = AccessTools.Field(typeof(Turbofan), "turbineAudioVolume");
            tfBaseP     = AccessTools.Field(typeof(Turbofan), "turbineAudioBasePitch");
            tfRangeP    = AccessTools.Field(typeof(Turbofan), "turbineAudioPitchRange");

            teAudioField = AccessTools.Field(typeof(TurbineEngine), "turbineAudio");
            mslFlightSound = AccessTools.Field(typeof(Missile), "flightSound");
            abNestedType = typeof(JetNozzle).GetNestedType("Afterburner", BindingFlags.Public | BindingFlags.NonPublic);
            if (abNestedType != null)
            {
                abExtField     = AccessTools.Field(abNestedType, "exteriorSound");
                abIntField     = AccessTools.Field(abNestedType, "interiorSound");
                abVolField     = AccessTools.Field(abNestedType, "afterburnerVolume");
                abSourceField  = AccessTools.Field(abNestedType, "source");
                abDistantField = AccessTools.Field(abNestedType, "distantSource");
            }
            jnInstanceFields = typeof(JetNozzle).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        static void EnsureDonorAudioHarvested()
        {
            if (vanillaAssetsHarvested) return;
            if (Encyclopedia.i == null || Encyclopedia.i.aircraft == null || Encyclopedia.i.aircraft.Count == 0) return;
            vanillaAssetsHarvested = true;

            try
            {
                EnsureEngineFieldCache();
                if (cachedMaterials == null) cachedMaterials = Resources.FindObjectsOfTypeAll<Material>();
                if (matMap == null) matMap = BuildLookup(cachedMaterials);
                if (cachedAudioClips == null) cachedAudioClips = Resources.FindObjectsOfTypeAll<AudioClip>();
                if (clipMap == null) clipMap = BuildLookup(cachedAudioClips);

                for (int i = 0; i < Encyclopedia.i.aircraft.Count; i++)
                {
                    var def = Encyclopedia.i.aircraft[i];
                    if (def == null || def.unitPrefab == null) continue;
                    var go = def.unitPrefab;

                    var tjs = go.GetComponentsInChildren<Turbojet>(true);
                    for (int k = 0; k < tjs.Length; k++)
                    {
                        if (donorJetExtSpool == null && tjExtSpool != null) donorJetExtSpool = tjExtSpool.GetValue(tjs[k]) as AudioClip;
                        if (donorJetIntSpool == null && tjIntSpool != null) donorJetIntSpool = tjIntSpool.GetValue(tjs[k]) as AudioClip;
                        if (donorJetIntakeClip == null && tjIntakeSrc != null)
                        {
                            var inSrc = tjIntakeSrc.GetValue(tjs[k]) as AudioSource;
                            if (inSrc != null && inSrc.clip != null) donorJetIntakeClip = inSrc.clip;
                        }
                        if (donorMixerGroup == null && tjSpoolSrc != null)
                        {
                            var spSrc = tjSpoolSrc.GetValue(tjs[k]) as AudioSource;
                            if (spSrc != null && spSrc.outputAudioMixerGroup != null) donorMixerGroup = spSrc.outputAudioMixerGroup;
                        }
                    }

                    var tes = go.GetComponentsInChildren<TurbineEngine>(true);
                    for (int k = 0; k < tes.Length; k++)
                    {
                        if (donorTurbineClip == null && teAudioField != null)
                        {
                            var src = teAudioField.GetValue(tes[k]) as AudioSource;
                            if (src != null && src.clip != null) donorTurbineClip = src.clip;
                        }
                    }

                    if (abNestedType != null)
                    {
                        var jns = go.GetComponentsInChildren<JetNozzle>(true);
                        for (int k = 0; k < jns.Length; k++)
                            ScanJetNozzleAfterburners(jns[k], jnInstanceFields, abNestedType, abExtField, abIntField, true);
                    }

                    var clips = go.GetComponentsInChildren<AudioSource>(true);
                    for (int k = 0; k < clips.Length; k++)
                    {
                        var c = clips[k] != null ? clips[k].clip : null;
                        if (c != null && !string.IsNullOrEmpty(c.name) && !clipMap.ContainsKey(c.name))
                            clipMap[c.name] = c;
                    }
                    var rens = go.GetComponentsInChildren<Renderer>(true);
                    bool isVanillaAircraft = IsVanillaAircraftName(def.unitName);
                    for (int k = 0; k < rens.Length; k++)
                    {
                        var mats = rens[k] != null ? rens[k].sharedMaterials : null;
                        if (mats == null) continue;
                        for (int m = 0; m < mats.Length; m++)
                        {
                            var mat = mats[m];
                            if (mat == null) continue;
                            if (!string.IsNullOrEmpty(mat.name) && !matMap.ContainsKey(mat.name))
                                matMap[mat.name] = mat;

                            if (isVanillaAircraft)
                            {
                                string mName = mat.name ?? "";
                                bool isOpaque = ContainsAny(mName, "frame", "metal", "fuselage", "hull", "body", "wing", "panel", "skin", "paint", "livery", "cockpit_int");
                                if (!isOpaque && ContainsAny(mName, "canopy", "glass"))
                                {
                                    var sh = mat.shader;
                                    if (sh != null && sh.isSupported &&
                                        sh.name != "Hidden/InternalErrorShader" &&
                                        sh.name.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        vanillaGlassShaders.Add(sh);
                                        if (ContainsAny(mName, "_int", "interior"))
                                        {
                                            if (donorCanopyIntMat == null) donorCanopyIntMat = mat;
                                        }
                                        else
                                        {
                                            if (donorCanopyExtMat == null) donorCanopyExtMat = mat;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (isVanillaAircraft && donorTacScreenUIPrefab == null && cockpitTacPrefabField != null)
                    {
                        var ck = go.GetComponentInChildren<Cockpit>(true);
                        if (ck != null)
                            donorTacScreenUIPrefab = cockpitTacPrefabField.GetValue(ck) as GameObject;
                    }
                }

                if (Encyclopedia.i.missiles != null)
                {
                    for (int i = 0; i < Encyclopedia.i.missiles.Count; i++)
                    {
                        var mDef = Encyclopedia.i.missiles[i];
                        if (mDef == null || mDef.unitPrefab == null) continue;
                        var srcs = mDef.unitPrefab.GetComponentsInChildren<AudioSource>(true);
                        for (int k = 0; k < srcs.Length; k++)
                        {
                            var c = srcs[k] != null ? srcs[k].clip : null;
                            if (c != null)
                            {
                                if (donorMissileClip == null) donorMissileClip = c;
                                if (!string.IsNullOrEmpty(c.name) && !clipMap.ContainsKey(c.name))
                                    clipMap[c.name] = c;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning($"EnsureDonorAudioHarvested error: {e.Message}");
            }
        }

        static void ScanJetNozzleAfterburners(JetNozzle jn, FieldInfo[] jnFields, Type abType, FieldInfo abExt, FieldInfo abInt, bool harvestOnly, FieldInfo abVol = null)
        {
            if (jn == null) return;
            for (int f = 0; f < jnFields.Length; f++)
            {
                var fi = jnFields[f];
                var ft = fi.FieldType;
                if (ft == abType)
                {
                    HandleAfterburner(jn, fi.GetValue(jn), abExt, abInt, harvestOnly, abVol);
                }
                else if (ft.IsArray && ft.GetElementType() == abType)
                {
                    var arr = fi.GetValue(jn) as Array;
                    if (arr != null)
                        for (int idx = 0; idx < arr.Length; idx++)
                            HandleAfterburner(jn, arr.GetValue(idx), abExt, abInt, harvestOnly, abVol);
                }
            }
        }

        static void HandleAfterburner(JetNozzle jn, object ab, FieldInfo abExt, FieldInfo abInt, bool harvestOnly, FieldInfo abVol)
        {
            if (ab == null) return;
            if (harvestOnly)
            {
                if (donorAbExt == null && abExt != null) donorAbExt = abExt.GetValue(ab) as AudioClip;
                if (donorAbInt == null && abInt != null) donorAbInt = abInt.GetValue(ab) as AudioClip;
            }
            else
            {
                if (abExt != null && abExt.GetValue(ab) == null && donorAbExt != null) abExt.SetValue(ab, donorAbExt);
                if (abInt != null && abInt.GetValue(ab) == null && donorAbInt != null) abInt.SetValue(ab, donorAbInt);
                if (abVol != null && (float)abVol.GetValue(ab) <= 0f) abVol.SetValue(ab, 0.9f);
                if (abSourceField != null && abSourceField.GetValue(ab) == null && donorAbExt != null)
                {
                    var src = CreateEngineAudioSource(jn.gameObject, donorAbExt);
                    abSourceField.SetValue(ab, src);
                }
                if (abDistantField != null && abDistantField.GetValue(ab) == null && donorAbExt != null)
                {
                    var dsrc = CreateEngineAudioSource(jn.gameObject, donorAbExt);
                    abDistantField.SetValue(ab, dsrc);
                }
            }
        }

        static AudioSource CreateEngineAudioSource(GameObject go, AudioClip clip)
        {
            var src = go.AddComponent<AudioSource>();
            src.spatialBlend = 1f;
            src.loop = true;
            src.dopplerLevel = 0.5f;
            src.minDistance = 15f;
            src.maxDistance = 2500f;
            src.playOnAwake = true;
            if (donorMixerGroup != null) src.outputAudioMixerGroup = donorMixerGroup;
            if (clip != null)
            {
                src.clip = clip;
                src.Play();
            }
            return src;
        }

        static void EnsureAircraftEngineAudio(Aircraft ac)
        {
            if (ac == null) return;
            EnsureDonorAudioHarvested();
            EnsureEngineFieldCache();

            FixSpoolComponentAudio(ac.GetComponentsInChildren<Turbojet>(true), donorJetExtSpool, donorJetIntSpool, tjExtSpool, tjIntSpool, tjSpoolSrc, tjIntakeSrc, tjVol, tjBaseP, tjRangeP);
            FixSpoolComponentAudio(ac.GetComponentsInChildren<Turbofan>(true), donorJetExtSpool, donorJetIntSpool, tfExtSpool, tfIntSpool, tfSpoolSrc, tfIntakeSrc, tfVol, tfBaseP, tfRangeP);

            var tes = ac.GetComponentsInChildren<TurbineEngine>(true);
            for (int i = 0; i < tes.Length; i++)
            {
                if (teAudioField != null && donorTurbineClip != null)
                {
                    var src = teAudioField.GetValue(tes[i]) as AudioSource;
                    if (src != null && src.clip == null)
                    {
                        src.clip = donorTurbineClip;
                        if (donorMixerGroup != null && src.outputAudioMixerGroup == null) src.outputAudioMixerGroup = donorMixerGroup;
                    }
                }
            }

            if (abNestedType != null)
            {
                var jns = ac.GetComponentsInChildren<JetNozzle>(true);
                for (int i = 0; i < jns.Length; i++)
                    ScanJetNozzleAfterburners(jns[i], jnInstanceFields, abNestedType, abExtField, abIntField, false, abVolField);
            }
        }

        static void FixSpoolComponentAudio<T>(T[] comps, AudioClip extDonor, AudioClip intDonor,
            FieldInfo fExt, FieldInfo fInt, FieldInfo fSpool, FieldInfo fIntake, FieldInfo fVol, FieldInfo fBaseP, FieldInfo fRangeP) where T : Component
        {
            if (comps == null || comps.Length == 0) return;

            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                var ext = fExt != null ? fExt.GetValue(c) as AudioClip : null;
                if (ext == null && extDonor != null && fExt != null)
                {
                    fExt.SetValue(c, extDonor);
                    ext = extDonor;
                }
                if (fInt != null && fInt.GetValue(c) == null && intDonor != null)
                    fInt.SetValue(c, intDonor);

                if (fSpool != null)
                {
                    var src = fSpool.GetValue(c) as AudioSource;
                    if (src == null)
                    {
                        src = CreateEngineAudioSource(c.gameObject, ext);
                        fSpool.SetValue(c, src);
                    }
                    else
                    {
                        if (src.clip == null && ext != null) src.clip = ext;
                        if (donorMixerGroup != null && src.outputAudioMixerGroup == null) src.outputAudioMixerGroup = donorMixerGroup;
                        if (!src.isPlaying && src.clip != null) src.Play();
                    }
                }

                if (fIntake != null)
                {
                    var inSrc = fIntake.GetValue(c) as AudioSource;
                    var inClip = donorJetIntakeClip ?? ext;
                    if (inSrc == null)
                    {
                        inSrc = CreateEngineAudioSource(c.gameObject, inClip);
                        fIntake.SetValue(c, inSrc);
                    }
                    else
                    {
                        if (inSrc.clip == null && inClip != null) inSrc.clip = inClip;
                        if (donorMixerGroup != null && inSrc.outputAudioMixerGroup == null) inSrc.outputAudioMixerGroup = donorMixerGroup;
                        if (!inSrc.isPlaying && inSrc.clip != null) inSrc.Play();
                    }
                }

                if (fVol != null && (float)fVol.GetValue(c) <= 0f) fVol.SetValue(c, 0.85f);
                if (fBaseP != null && (float)fBaseP.GetValue(c) <= 0f) fBaseP.SetValue(c, 0.6f);
                if (fRangeP != null && (float)fRangeP.GetValue(c) <= 0f) fRangeP.SetValue(c, 0.8f);
            }
        }

        static void MissileAwakePostfix(Missile __instance)
        {
            if (__instance == null) return;
            try
            {
                EnsureDonorAudioHarvested();
                if (cachedUrpLit == null)
                    cachedUrpLit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                if (cachedParticlesUnlit == null)
                    cachedParticlesUnlit = Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? Shader.Find("Particles/Standard Unlit");

                var renderers = __instance.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    var ren = renderers[r];
                    if (ren == null) continue;
                    bool isParticle = ren is ParticleSystemRenderer || ren is TrailRenderer;
                    var mats = ren.sharedMaterials;
                    if (mats == null) continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        var mat = mats[m];
                        if (mat == null) continue;
                        var sh = mat.shader;
                        bool isBroken = sh == null || !sh.isSupported ||
                                        sh.name == "Hidden/InternalErrorShader" ||
                                        sh.name.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isBroken) continue;

                        if (isParticle && cachedParticlesUnlit != null)
                            mat.shader = cachedParticlesUnlit;
                        else if (cachedUrpLit != null)
                            mat.shader = cachedUrpLit;
                    }
                }

                if (donorMissileClip != null)
                {
                    if (mslFlightSound != null)
                    {
                        var fs = mslFlightSound.GetValue(__instance) as AudioSource;
                        if (fs != null)
                        {
                            if (fs.clip == null) fs.clip = donorMissileClip;
                            if (donorMixerGroup != null && fs.outputAudioMixerGroup == null) fs.outputAudioMixerGroup = donorMixerGroup;
                        }
                    }
                    var srcs = __instance.GetComponentsInChildren<AudioSource>(true);
                    for (int i = 0; i < srcs.Length; i++)
                    {
                        if (srcs[i] == null) continue;
                        if (srcs[i].clip == null) srcs[i].clip = donorMissileClip;
                        if (donorMixerGroup != null && srcs[i].outputAudioMixerGroup == null) srcs[i].outputAudioMixerGroup = donorMixerGroup;
                    }
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning($"MissileAwakePostfix error: {e.Message}");
            }
        }

        static bool ContainsAny(string src, params string[] needles)
        {
            if (string.IsNullOrEmpty(src)) return false;
            for (int i = 0; i < needles.Length; i++)
                if (src.IndexOf(needles[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        // --- 3. Blueprinter AssetResolver Fallbacks ---

        static void ResolveTypePrefix(ref string typeName)
        {
            if (!string.IsNullOrEmpty(typeName) && typeName.Contains("UnityEngine.PhysicMaterial"))
                typeName = typeName.Replace("UnityEngine.PhysicMaterial", "UnityEngine.PhysicsMaterial");
        }

        static void ResolveGameAssetPostfix(object assetRef, bool logMissing, ref bool missing, ref UnityEngine.Object __result)
        {
            if (__result != null || assetRef == null || assetRefNameField == null || assetRefTypeField == null)
                return;

            try
            {
                EnsureDonorAudioHarvested();
                string name = assetRefNameField.GetValue(assetRef) as string;
                string type = assetRefTypeField.GetValue(assetRef) as string;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(type)) return;

                UnityEngine.Object found = null;

                if (type.Contains("Material") && !type.Contains("Physic"))
                {
                    if (cachedMaterials == null)
                    {
                        cachedMaterials = Resources.FindObjectsOfTypeAll<Material>();
                        matMap = BuildLookup(cachedMaterials);
                    }
                    matMap.TryGetValue(name, out var mFound);
                    found = mFound;
                    if (found == null && ContainsAny(name, "canopy"))
                        found = ContainsAny(name, "_int", "interior")
                            ? (donorCanopyIntMat ?? donorCanopyExtMat ?? FindFirstMatching(cachedMaterials, "canopy_int", "canopy"))
                            : (donorCanopyExtMat ?? donorCanopyIntMat ?? FindFirstMatching(cachedMaterials, "canopy", "canopy_int"));
                    else if (found == null && ContainsAny(name, "engineglow", "afterburner"))
                        found = FindFirstMatching(cachedMaterials, "engineglow", "afterburner", "jetflame");
                }
                else if (type.Contains("AudioClip"))
                {
                    if (cachedAudioClips == null)
                    {
                        cachedAudioClips = Resources.FindObjectsOfTypeAll<AudioClip>();
                        clipMap = BuildLookup(cachedAudioClips);
                    }
                    clipMap.TryGetValue(name, out var aFound);
                    found = aFound;
                    if (found == null)
                    {
                        if (ContainsAny(name, "afterburner"))
                            found = FindFirstMatching(cachedAudioClips, "afterburner");
                        else if (ContainsAny(name, "turbine", "spool", "jet"))
                            found = FindFirstMatching(cachedAudioClips, "turbine", "spool", "jet");
                        else if (ContainsAny(name, "impact", "bullet"))
                            found = FindFirstMatching(cachedAudioClips, "impact", "bullet");
                        else if (ContainsAny(name, "radar", "blip"))
                            found = FindFirstMatching(cachedAudioClips, "radar", "blip");
                    }
                }
                else if (type.Contains("PhysicMaterial") || type.Contains("PhysicsMaterial"))
                {
                    if (cachedPhysicsMaterials == null)
                    {
                        cachedPhysicsMaterials = Resources.FindObjectsOfTypeAll<PhysicsMaterial>();
                        physMatMap = BuildLookup(cachedPhysicsMaterials);
                    }
                    physMatMap.TryGetValue(name, out var pFound);
                    found = pFound;
                    if (found == null && cachedPhysicsMaterials != null && cachedPhysicsMaterials.Length > 0)
                        found = cachedPhysicsMaterials[0];
                }
                else if (type.Contains("Texture2D") && ContainsAny(name, "canopyGrime", "scratches_detail", "grime"))
                {
                    found = GetClearTexture();
                }

                if (found != null)
                {
                    __result = found;
                    missing = false;
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning($"ResolveGameAssetPostfix error: {e.Message}");
            }
        }

        static Texture2D GetClearTexture()
        {
            if (cachedClearTex == null)
            {
                cachedClearTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                cachedClearTex.name = "NO035_Clear";
                cachedClearTex.SetPixel(0, 0, Color.clear);
                cachedClearTex.Apply();
            }
            return cachedClearTex;
        }

        static Dictionary<string, T> BuildLookup<T>(T[] arr) where T : UnityEngine.Object
        {
            var dict = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            if (arr == null) return dict;
            for (int i = 0; i < arr.Length; i++)
            {
                var o = arr[i];
                if (o != null && !string.IsNullOrEmpty(o.name) && !dict.ContainsKey(o.name))
                    dict[o.name] = o;
            }
            return dict;
        }

        static T FindByName<T>(T[] arr, string exactName) where T : UnityEngine.Object
        {
            if (arr == null) return null;
            for (int i = 0; i < arr.Length; i++)
            {
                var o = arr[i];
                if (o != null && string.Equals(o.name, exactName, StringComparison.OrdinalIgnoreCase))
                    return o;
            }
            return null;
        }

        static T FindFirstMatching<T>(T[] arr, params string[] keywords) where T : UnityEngine.Object
        {
            if (arr == null) return null;
            for (int k = 0; k < keywords.Length; k++)
            {
                string kw = keywords[k];
                for (int i = 0; i < arr.Length; i++)
                {
                    var o = arr[i];
                    if (o != null && o.name != null && o.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                        return o;
                }
            }
            return null;
        }

        // --- 4. Loadout & Blueprinter MemberPathSetter Fixes ---

        static bool MemberPathTryApplyPrefix(object target, string memberPath, object asset, ref bool __result)
        {
            if (target is AircraftParameters par && asset is WeaponMount wm && !string.IsNullOrEmpty(memberPath))
            {
                var mStd = RxStandardLoadoutWeapon.Match(memberPath);
                if (mStd.Success)
                {
                    int idx0 = int.Parse(mStd.Groups[1].Value);
                    int idx1 = int.Parse(mStd.Groups[2].Value);
                    if (par.StandardLoadouts != null && idx0 >= 0 && idx0 < par.StandardLoadouts.Length && par.StandardLoadouts[idx0] != null)
                    {
                        if (par.StandardLoadouts[idx0].loadout == null)
                            par.StandardLoadouts[idx0].loadout = new Loadout();
                        SetLoadoutWeapon(par.StandardLoadouts[idx0].loadout, idx1, wm);
                        __result = true;
                        return false;
                    }
                    return true;
                }

                var mLeg = RxLegacyLoadoutWeapon.Match(memberPath);
                if (mLeg.Success && loadoutsField != null)
                {
                    int idx0 = int.Parse(mLeg.Groups[1].Value);
                    int idx1 = int.Parse(mLeg.Groups[2].Value);
                    var legacyList = loadoutsField.GetValue(par) as List<Loadout>;
                    if (legacyList == null)
                    {
                        legacyList = new List<Loadout>();
                        loadoutsField.SetValue(par, legacyList);
                    }
                    while (legacyList.Count <= idx0)
                        legacyList.Add(new Loadout());
                    if (legacyList[idx0] == null)
                        legacyList[idx0] = new Loadout();
                    SetLoadoutWeapon(legacyList[idx0], idx1, wm);
                    __result = true;
                    return false;
                }

                var mDef = RxDefaultPlayerLoadoutWeapon.Match(memberPath);
                if (mDef.Success)
                {
                    int idx = int.Parse(mDef.Groups[1].Value);
                    if (par.DefaultPlayerLoadout == null)
                        par.DefaultPlayerLoadout = new Loadout();
                    SetLoadoutWeapon(par.DefaultPlayerLoadout, idx, wm);
                    __result = true;
                    return false;
                }
            }
            return true;
        }

        static void SetLoadoutWeapon(Loadout lo, int idx, WeaponMount wm)
        {
            if (lo == null || weaponsField == null || idx < 0) return;
            var list = weaponsField.GetValue(lo) as List<WeaponMount>;
            if (list == null)
            {
                list = new List<WeaponMount>();
                weaponsField.SetValue(lo, list);
            }
            while (list.Count <= idx)
                list.Add(null);
            list[idx] = wm;

            if (runtimeMountsField != null)
            {
                var rtList = runtimeMountsField.GetValue(lo) as List<Loadout.Mount>;
                if (rtList == null)
                {
                    rtList = new List<Loadout.Mount>();
                    runtimeMountsField.SetValue(lo, rtList);
                }
                while (rtList.Count <= idx)
                    rtList.Add(new Loadout.Mount(null));
                rtList[idx] = new Loadout.Mount(wm);
            }
        }

        static void SyncLoadout(Loadout lo)
        {
            if (lo == null || weaponsField == null || runtimeMountsField == null) return;
            var wmList = weaponsField.GetValue(lo) as List<WeaponMount>;
            if (wmList == null || wmList.Count == 0) return;

            var rtList = runtimeMountsField.GetValue(lo) as List<Loadout.Mount>;
            if (rtList == null || rtList.Count != wmList.Count)
            {
                if (rtList == null)
                {
                    rtList = new List<Loadout.Mount>(wmList.Count);
                    runtimeMountsField.SetValue(lo, rtList);
                }
                else
                {
                    rtList.Clear();
                }
                for (int i = 0; i < wmList.Count; i++)
                    rtList.Add(new Loadout.Mount(wmList[i]));
            }
        }

        static void AfterLoadPostfix(Encyclopedia __instance)
        {
            try
            {
                if (GameAssets.i != null)
                {
                    foreach (var pmName in new[] { "terrainMaterial", "debrisMaterial", "frictionlessMaterial", "WaterMaterial" })
                    {
                        var pmField = AccessTools.Field(typeof(GameAssets), pmName);
                        if (pmField != null && pmField.GetValue(GameAssets.i) == null && pmField.FieldType.Name == "PhysicMaterial")
                        {
                            var pmObj = Activator.CreateInstance(pmField.FieldType) as PhysicsMaterial;
                            if (pmObj != null)
                            {
                                pmObj.name = "NO035_" + pmName;
                                if (pmName == "frictionlessMaterial")
                                {
                                    pmObj.dynamicFriction = 0f;
                                    pmObj.staticFriction = 0f;
                                }
                                else
                                {
                                    pmObj.dynamicFriction = 0.8f;
                                    pmObj.staticFriction = 0.9f;
                                }
                                pmField.SetValue(GameAssets.i, pmObj);
                            }
                        }
                    }
                }

                var enc = __instance ?? Encyclopedia.i;
                if (enc == null || enc.aircraft == null) return;
                foreach (var def in enc.aircraft)
                {
                    var par = def != null ? def.aircraftParameters : null;
                    if (par == null) continue;
                    var wm = def.unitPrefab != null ? def.unitPrefab.GetComponent<WeaponManager>() : null;
                    EnsureAircraftLoadouts(par, wm);
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning("AfterLoadPostfix error: " + e.Message);
            }
        }

        static bool HasAnyWeapon(Loadout lo)
        {
            if (lo == null) return false;
            var mounts = lo.mounts;
            if (mounts == null || mounts.Count == 0) return false;
            for (int i = 0; i < mounts.Count; i++)
            {
                if (mounts[i].WeaponMount != null)
                    return true;
            }
            return false;
        }

        static Loadout BuildDefaultLoadoutFromHardpoints(WeaponManager wm)
        {
            if (wm == null || wm.hardpointSets == null || wm.hardpointSets.Length == 0)
                return null;

            var mounts = new List<Loadout.Mount>(wm.hardpointSets.Length);
            var wms = new List<WeaponMount>(wm.hardpointSets.Length);
            bool anyAdded = false;

            for (int i = 0; i < wm.hardpointSets.Length; i++)
            {
                var hs = wm.hardpointSets[i];
                WeaponMount chosen = null;

                if (hs != null && hs.weaponOptions != null && hs.weaponOptions.Count > 0)
                {
                    var valid = new List<WeaponMount>();
                    for (int j = 0; j < hs.weaponOptions.Count; j++)
                    {
                        if (hs.weaponOptions[j] != null)
                            valid.Add(hs.weaponOptions[j]);
                    }

                    if (valid.Count == 1 || ContainsAny(hs.name ?? "",
                        "cannon", "gun", "rotary", "gsh", "m61", "vulcan",
                        "20mm", "27mm", "30mm", "23mm", "12.7mm",
                        "hook", "jammer", "jamming", "turret", "internal"))
                    {
                        if (valid.Count > 0) chosen = valid[0];
                    }
                    else if (valid.Count > 0)
                    {
                        for (int j = 0; j < valid.Count; j++)
                        {
                            var opt = valid[j];
                            string optName = opt.name ?? "";
                            string wName = opt.info != null ? (opt.info.weaponName ?? "") : "";
                            if (!ContainsAny(optName, "nuke", "nuclear", "kt", "mt", "b61", "gpm", "thermo", "fusion", "empty") &&
                                !ContainsAny(wName, "nuke", "nuclear", "kt", "mt", "b61", "gpm", "thermo", "fusion", "empty"))
                            {
                                chosen = opt;
                                break;
                            }
                        }
                        if (chosen == null) chosen = valid[0];
                    }
                }

                if (chosen != null)
                {
                    mounts.Add(new Loadout.Mount(chosen));
                    wms.Add(chosen);
                    anyAdded = true;
                }
                else
                {
                    mounts.Add(Loadout.Mount.Empty);
                    wms.Add(null);
                }
            }

            if (!anyAdded) return null;

            var lo = new Loadout();
            if (runtimeMountsField != null) runtimeMountsField.SetValue(lo, mounts);
            if (weaponsField != null) weaponsField.SetValue(lo, wms);
            return lo;
        }

        static void EnsureAircraftLoadouts(AircraftParameters par, WeaponManager wm)
        {
            if (par == null) return;

            if (par.StandardLoadouts != null)
            {
                foreach (var sl in par.StandardLoadouts)
                    if (sl != null) SyncLoadout(sl.loadout);
            }

            var legacyList = loadoutsField != null ? loadoutsField.GetValue(par) as List<Loadout> : null;
            if (legacyList != null)
            {
                foreach (var lo in legacyList) SyncLoadout(lo);
            }

            if (par.DefaultPlayerLoadout != null)
                SyncLoadout(par.DefaultPlayerLoadout);

            if (!HasAnyWeapon(par.DefaultPlayerLoadout))
            {
                Loadout fallback = null;
                if (par.StandardLoadouts != null)
                {
                    for (int i = 0; i < par.StandardLoadouts.Length; i++)
                    {
                        var sl = par.StandardLoadouts[i];
                        if (sl != null && !sl.disabled && HasAnyWeapon(sl.loadout))
                        {
                            fallback = sl.loadout.Clone();
                            break;
                        }
                    }
                }
                if (fallback == null && legacyList != null)
                {
                    for (int i = 0; i < legacyList.Count; i++)
                    {
                        if (HasAnyWeapon(legacyList[i]))
                        {
                            fallback = legacyList[i].Clone();
                            break;
                        }
                    }
                }
                if (fallback == null && wm != null)
                {
                    fallback = BuildDefaultLoadoutFromHardpoints(wm);
                    if (fallback != null)
                    {
                        string key = par.name ?? "unknown";
                        if (loggedDefaultLoadouts.Add(key))
                            CompatLog.Info($"Generated default loadout for '{key}' ({fallback.mounts.Count} hardpoints)");

                        if (par.StandardLoadouts == null || par.StandardLoadouts.Length == 0)
                        {
                            par.StandardLoadouts = new StandardLoadout[]
                            {
                                new StandardLoadout { Name = "Standard", FuelRatio = 1f, loadout = fallback.Clone() }
                            };
                        }
                        else
                        {
                            bool anyStdHasWeapon = false;
                            for (int i = 0; i < par.StandardLoadouts.Length; i++)
                            {
                                if (par.StandardLoadouts[i] != null && HasAnyWeapon(par.StandardLoadouts[i].loadout))
                                {
                                    anyStdHasWeapon = true;
                                    break;
                                }
                            }
                            if (!anyStdHasWeapon)
                            {
                                if (par.StandardLoadouts[0] == null)
                                    par.StandardLoadouts[0] = new StandardLoadout { Name = "Standard", FuelRatio = 1f };
                                par.StandardLoadouts[0].loadout = fallback.Clone();
                            }
                        }
                    }
                }

                if (fallback != null)
                    par.DefaultPlayerLoadout = fallback;
                else if (par.DefaultPlayerLoadout == null)
                    par.DefaultPlayerLoadout = new Loadout();
            }
        }

        static void LoadoutSelectorLoadDefaultsPrefix(LoadoutSelector __instance)
        {
            if (__instance == null || lsAircraftField == null) return;
            try
            {
                var ac = lsAircraftField.GetValue(__instance) as Aircraft;
                if (ac != null && ac.definition != null)
                    EnsureAircraftLoadouts(ac.definition.aircraftParameters, ac.weaponManager ?? ac.GetComponent<WeaponManager>());
            }
            catch (Exception e)
            {
                Log?.LogWarning($"LoadoutSelectorLoadDefaultsPrefix error: {e.Message}");
            }
        }

        static void GetRandomStandardLoadoutPrefix(AircraftParameters __instance, AircraftDefinition definition)
        {
            if (__instance == null) return;
            try
            {
                var wm = definition != null && definition.unitPrefab != null
                    ? definition.unitPrefab.GetComponent<WeaponManager>()
                    : null;
                EnsureAircraftLoadouts(__instance, wm);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"GetRandomStandardLoadoutPrefix error: {e.Message}");
            }
        }

        static void InitializeWeaponManagerPrefix(WeaponManager __instance)
        {
            if (__instance == null) return;
            try
            {
                var ac = __instance.GetComponentInParent<Aircraft>();
                if (ac != null && ac.definition != null)
                    EnsureAircraftLoadouts(ac.definition.aircraftParameters, __instance);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"InitializeWeaponManagerPrefix error: {e.Message}");
            }
        }

        static void EnsureLocalTacScreenAudioSource(Component host)
        {
            if (host == null || tsaRegisteredField == null || tsaSourceField == null) return;
            var current = tsaRegisteredField.GetValue(null) as TacScreenAudioSource;
            if (current != null && (tsaSourceField.GetValue(current) as AudioSource) != null)
                return;

            var ac = host.GetComponentInParent<Aircraft>();
            var tsa = ac != null ? ac.GetComponentInChildren<TacScreenAudioSource>(true) : host.GetComponent<TacScreenAudioSource>();
            if (tsa == null)
                tsa = host.gameObject.AddComponent<TacScreenAudioSource>();

            var src = tsaSourceField.GetValue(tsa) as AudioSource;
            if (src == null)
                src = tsa.GetComponent<AudioSource>() ?? tsa.gameObject.AddComponent<AudioSource>();

            src.spatialBlend = 0f;
            src.playOnAwake = false;
            src.loop = false;
            if (donorMixerGroup != null && src.outputAudioMixerGroup == null)
                src.outputAudioMixerGroup = donorMixerGroup;

            tsaSourceField.SetValue(tsa, src);
            tsaRegisteredField.SetValue(null, tsa);

            if (!loggedBootAudioFallback)
            {
                loggedBootAudioFallback = true;
                CompatLog.Info("Provided fallback TacScreenAudioSource for cockpit BootHandler");
            }
        }

        static void CockpitInitPrefix(Cockpit __instance)
        {
            if (__instance == null) return;
            try
            {
                if (CombatHUD.i == null || CombatHUD.i.aircraft == null || cockpitAircraftField == null) return;
                if (!ReferenceEquals(CombatHUD.i.aircraft, cockpitAircraftField.GetValue(__instance))) return;

                EnsureDonorAudioHarvested();
                EnsureLocalTacScreenAudioSource(__instance);

                if (cockpitTacPrefabField != null && cockpitTacPrefabField.GetValue(__instance) == null && donorTacScreenUIPrefab != null)
                    cockpitTacPrefabField.SetValue(__instance, donorTacScreenUIPrefab);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"CockpitInitPrefix error: {e.Message}");
            }
        }

        static void BootHandlerStartPrefix(BootHandler __instance)
        {
            if (__instance == null) return;
            try
            {
                EnsureDonorAudioHarvested();
                EnsureLocalTacScreenAudioSource(__instance);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"BootHandlerStartPrefix error: {e.Message}");
            }
        }

        static void GetMountsPrefix(Loadout __instance)
        {
            SyncLoadout(__instance);
        }

        static void ClonePostfix(Loadout __instance, Loadout __result)
        {
            if (__instance == null || __result == null || weaponsField == null) return;
            var src = weaponsField.GetValue(__instance) as List<WeaponMount>;
            if (src != null)
                weaponsField.SetValue(__result, new List<WeaponMount>(src));
        }

        static bool bpChecked;
        static void FinishLoadPostfix(ref UniTask __result, CancellationToken cancel)
        {
            if (!bpChecked)
            {
                bpChecked = true;
                var t = AccessTools.TypeByName("Blueprinter.EncyclopediaPreloadHold");
                if (t != null && t.Assembly.GetName().Version < new Version(2, 2, 0))
                    bpHoldPostfix = AccessTools.Method(t, "Postfix");
            }
            if (bpHoldPostfix != null)
            {
                try
                {
                    object[] args = new object[] { __result, cancel };
                    bpHoldPostfix.Invoke(null, args);
                    if (args[0] is UniTask ut) __result = ut;
                }
                catch (Exception e)
                {
                    Log?.LogWarning("Blueprinter FinishLoad bridge error: " + e.Message);
                }
            }
        }

        static bool LoadPrefabPrefix(string path, CancellationToken cancel, Action<GameObject> callback, ref UniTask __result)
        {
            try
            {
                var go = Resources.Load<GameObject>(path);
                callback?.Invoke(go);
            }
            catch (Exception e)
            {
                Log?.LogWarning($"LoadPrefab('{path}') error: {e.Message}");
            }
            __result = default(UniTask);
            return false;
        }
    }
}
