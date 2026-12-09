using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;
using DeliveryDriver.City;
using UnityEditor.SceneManagement;
using TrafficSystem;
using TrafficSystem.Spline;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeliveryDriver.EditorTools
{
    // One integrated gameplay preview, not a manual PhysicsScene.Simulate rig.
    internal static partial class ProceduralWorldPilotDriveCheck
    {
        private const string PlayableMenu="Tools/Delivery Driver/City/Play Istanbul District";
        private const string PlayableKey="DeliveryDriver.PlayableDistrict.Source";
        private const string PreviewNpcPrefab="Assets/Prefabs/NPCs/Minivan_NPC.prefab";
        private const string PreviewRateSavedKey="DeliveryDriver.PlayableDistrict.RateSaved";
        private const string PreviewRateKey="DeliveryDriver.PlayableDistrict.PreviousRate";
        private static Rigidbody previewPlayer;
        private static CarController previewController;
        private static CameraFollow previewFollow;
        private static NpcSpawner previewSpawner;
        private static string previewSource;
        private static double previewStarted,previewNextSample,previewNextReport;
        private static Vector3 previewPriorPlayer;
        private static float previewPlayerDistance,previewNpcDistance,previewFrameMax,previewFrameSum;
        private static int previewFrameCount,previewPeakNpcs,previewTransitions,previewFaults,previewWaiting;
        private static int previewJunctionWait,previewTrafficWait,previewStationary;
        private static int previewLastFrame=-1,previewSlow33,previewSlow50,previewSlow100;
        private static float previewWarmupMax;
        private static readonly List<NpcCarAgent> previewActive=new List<NpcCarAgent>(8);
        private static readonly List<NpcCarAgent> previewGone=new List<NpcCarAgent>(8);
        private static readonly HashSet<NpcCarAgent> previewLive=new HashSet<NpcCarAgent>();
        private sealed class PreviewObservation
        {
            public Vector3 position;
            public SplineRoad road;
        }
        private static readonly Dictionary<NpcCarAgent,PreviewObservation> previewObserved=new Dictionary<NpcCarAgent,PreviewObservation>();

        [InitializeOnLoadMethod]
        private static void InstallPlayableDistrictHook()
        {
            EditorApplication.playModeStateChanged-=OnPlayableDistrictState;
            EditorApplication.playModeStateChanged+=OnPlayableDistrictState;
        }

        internal static bool IsAuditedDistrictSourceScene(Scene scene) =>
            scene.IsValid() && scene.isLoaded &&
            (scene.name.StartsWith("RoadRepairPilot_", StringComparison.Ordinal) ||
             scene.name.StartsWith("GeneratedDistrictPilot_", StringComparison.Ordinal));

        internal static bool IsPlayableDistrictCopyScene(Scene scene) =>
            scene.IsValid() && scene.isLoaded &&
            (scene.name.StartsWith("PlayableDistrict_RoadRepairPilot_", StringComparison.Ordinal) ||
             scene.name.StartsWith("PlayableDistrict_GeneratedDistrictPilot_", StringComparison.Ordinal)) &&
            scene.path.StartsWith("Assets/ProceduralPilotTests/", StringComparison.Ordinal);

        [MenuItem(PlayableMenu,true)]
        private static bool CanPlayDistrict()=>CanRun()&&!PilotManualDriveWindow.HasLiveSession;

        [MenuItem(PlayableMenu,false,2)]
        private static void PlayDistrict()
        {
            try
            {
                var scene=SceneManager.GetActiveScene();
                if(!CanPlayDistrict()||SceneManager.sceneCount!=1||scene.isDirty||
                    !IsAuditedDistrictSourceScene(scene))
                    throw new InvalidOperationException("Open only the clean audited RoadRepairPilot or GeneratedDistrictPilot scene.");
                var verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(scene);
                if(verify==null)throw new InvalidOperationException("Missing district evidence.");
                verify();
                if(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath)==null||
                    AssetDatabase.LoadAssetAtPath<GameObject>(PreviewNpcPrefab)==null)
                    throw new InvalidOperationException("Player or NPC prefab missing.");
                SessionState.SetString(PlayableKey,scene.path);
                EditorApplication.EnterPlaymode();
            }
            catch(Exception ex)
            {
                SessionState.EraseString(PlayableKey);
                Debug.LogError("[ProceduralWorld] V10 PLAYABLE DISTRICT BLOCKED: "+ex.Message);
                Debug.LogException(ex);
            }
        }

        private static void OnPlayableDistrictState(PlayModeStateChange state)
        {
            if(state==PlayModeStateChange.EnteredPlayMode)
            {
                string path=SessionState.GetString(PlayableKey,"");
                SessionState.EraseString(PlayableKey);
                if(string.IsNullOrEmpty(path))return;
                try{StartPlayableDistrict(path);}
                catch(Exception ex)
                {
                    Debug.LogError("[ProceduralWorld] V10 PLAYABLE DISTRICT BLOCKED: "+ex.Message);
                    Debug.LogException(ex);
                    EditorApplication.ExitPlaymode();
                }
            }
            else if(state==PlayModeStateChange.ExitingPlayMode)
            {
                try
                {
                    if(previewPlayer!=null&&previewSpawner!=null)ReportPlayableDistrict("SESSION SUMMARY");
                }
                finally
                {
                    RestorePreviewFrameRate();
                    ClearPlayableObservation();
                }
            }
            else if(state==PlayModeStateChange.EnteredEditMode)
            {
                SessionState.EraseString(PlayableKey);
                RestorePreviewFrameRate();
                ClearPlayableObservation();
            }
        }

        private static void RestorePreviewFrameRate()
        {
            if(!SessionState.GetBool(PreviewRateSavedKey,false))return;
            Application.targetFrameRate=SessionState.GetInt(PreviewRateKey,-1);
            SessionState.EraseBool(PreviewRateSavedKey);
            SessionState.EraseInt(PreviewRateKey);
        }

        private static void StartPlayableDistrict(string path)
        {
            ClearPlayableObservation();
            var scene=SceneManager.GetActiveScene();
            if(scene.path!=path||SceneManager.sceneCount!=1||!scene.GetPhysicsScene().Equals(Physics.defaultPhysicsScene))
                throw new InvalidOperationException("Unexpected Play Mode scene or physics scene.");
            if(UnityEngine.Object.FindObjectsByType<CarController>(FindObjectsSortMode.None).Length!=0||
                UnityEngine.Object.FindObjectsByType<NpcSpawner>(FindObjectsSortMode.None).Length!=0||
                UnityEngine.Object.FindObjectsByType<NpcCarAgent>(FindObjectsSortMode.None).Length!=0)
                throw new InvalidOperationException("Existing gameplay vehicles/spawner conflict with district preview.");
            var root=scene.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roads=root.GetComponentsInChildren<SplineRoad>(false).Where(r=>r.IsUsable).ToList();
            var visuals=root.transform.Find("Roads and junction visuals");
            if(visuals==null||roads.Count<3)throw new InvalidOperationException("Missing district graph or road surfaces.");
            var asphalt=visuals.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&!c.isTrigger&&
                c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null).ToList();
            if(asphalt.Count<roads.Count)throw new InvalidOperationException("Missing asphalt surfaces.");
            var ground=root.GetComponentsInChildren<TerrainCollider>(false).Single();
            var car=ReadVehicle();
            var cycleRoads=new HashSet<SplineRoad>(FindCycles(roads).SelectMany(c=>c.roads));
            Physics.SyncTransforms();
            if(!TryPlayableSpawn(roads,cycleRoads,asphalt,ground,car,out Vector3 position,out Quaternion rotation,out SplineRoad spawnRoad))
                throw new InvalidOperationException("No verified player lane spawn with forward corridor.");
            var playerPrefab=AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var npcPrefab=AssetDatabase.LoadAssetAtPath<GameObject>(PreviewNpcPrefab);
            if(playerPrefab==null||npcPrefab==null)throw new InvalidOperationException("Missing vehicle prefab.");
            var session=PlayableDistrictBootstrap.Launch(root,playerPrefab,npcPrefab,position,rotation,
                roads.Count,asphalt.Count);
            previewPlayer=session.Player;
            previewController=session.Controller;
            previewFollow=session.Follow;
            previewSpawner=session.Spawner;
            SessionState.SetInt(PreviewRateKey,Application.targetFrameRate);
            SessionState.SetBool(PreviewRateSavedKey,true);
            Application.targetFrameRate=60;
            previewSource=path;
            previewStarted=EditorApplication.timeSinceStartup;
            previewNextSample=previewStarted+.25;
            previewNextReport=previewStarted+15;
            previewPriorPlayer=previewPlayer.position;
            EditorApplication.update+=ObservePlayableDistrict;
            EditorApplication.ExecuteMenuItem("Window/General/Game");
            Debug.Log("[ProceduralWorld] V10 PLAYABLE DISTRICT READY: "+path+"; "+roads.Count+
                " roads, player "+spawnRoad.name+", target 6 NPCs, actual Play Mode, W/A/S/D or arrows; Space handbrake. "+
                "Traffic safety preview: physical contact telemetry, conservative braking and junction clearance. "+
                "Requested Game view target "+Application.targetFrameRate+" FPS, VSync count "+QualitySettings.vSyncCount+". "+
                "Continuous chase orbit with fixed base FOV; input transition timing. "+
                "Through-route roads "+previewSpawner.DistrictPreviewThroughRoadCount+
                ", spawn roads "+previewSpawner.DistrictPreviewSpawnRoadCount+". "+
                "Terminal hold only; automatic turnaround not enabled. Stop Play Mode for session summary. Full Generate locked.");
        }

        // A saved playable copy is a new scene, not a modification of the
        // audited source or the project's normal build scene list.
        internal static bool CanExportPlayableDistrict()
        {
            var scene=SceneManager.GetActiveScene();
            return CanPlayDistrict()&&SceneManager.sceneCount==1&&!scene.isDirty&&
                IsAuditedDistrictSourceScene(scene);
        }

        internal static string ExportPlayableDistrict()
        {
            if(!CanExportPlayableDistrict())
                throw new InvalidOperationException("Open only the clean audited RoadRepairPilot or GeneratedDistrictPilot scene.");
            var source=SceneManager.GetActiveScene();
            string sourcePath=source.path;
            var verify=ProceduralWorldGeneratorWindow.RequireWideDriveEvidence(source);
            if(verify==null)throw new InvalidOperationException("Missing district evidence.");
            verify();
            var root=source.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
            var roads=root.GetComponentsInChildren<SplineRoad>(false).Where(r=>r.IsUsable).ToList();
            var visuals=root.transform.Find("Roads and junction visuals");
            if(visuals==null||roads.Count<3)throw new InvalidOperationException("Missing district surfaces.");
            var asphalt=visuals.GetComponentsInChildren<MeshCollider>(false).Where(c=>c.enabled&&!c.isTrigger&&
                c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null).ToList();
            if(asphalt.Count<roads.Count)throw new InvalidOperationException("Missing asphalt surfaces.");
            var ground=root.GetComponentsInChildren<TerrainCollider>(false).Single();
            var playerPrefab=AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var npcPrefab=AssetDatabase.LoadAssetAtPath<GameObject>(PreviewNpcPrefab);
            if(playerPrefab==null||npcPrefab==null)throw new InvalidOperationException("Missing vehicle prefabs.");
            var cycles=new HashSet<SplineRoad>(FindCycles(roads).SelectMany(c=>c.roads));
            Physics.SyncTransforms();
            if(!TryPlayableSpawn(roads,cycles,asphalt,ground,ReadVehicle(),
                out Vector3 position,out Quaternion rotation,out SplineRoad road))
                throw new InvalidOperationException("No verified player lane spawn with forward corridor.");
            int roadCount=roads.Count,asphaltCount=asphalt.Count;
            string roadName=road.name;
            if(source.isDirty)throw new InvalidOperationException("Source changed during export preflight.");
            string folder=sourcePath.Substring(0,sourcePath.LastIndexOf('/'));
            string destination=AssetDatabase.GenerateUniqueAssetPath(folder+"/PlayableDistrict_"+source.name+".unity");
            bool copyCreated=false,completed=false;
            try
            {
                if(!EditorSceneManager.SaveScene(source,destination,true))
                    throw new InvalidOperationException("Could not save independent scene copy.");
                copyCreated=true;
                var copy=EditorSceneManager.OpenScene(destination,OpenSceneMode.Single);
                var copiedRoot=copy.GetRootGameObjects().Single(o=>o.name=="PW Physical Pilot - Neighborhood and Buildings");
                if(copy.GetRootGameObjects().Any(o=>o.GetComponentsInChildren<PlayableDistrictBootstrap>(true).Length!=0))
                    throw new InvalidOperationException("Unexpected existing bootstrap in copy.");
                var entry=new GameObject("PW Playable District Entry").AddComponent<PlayableDistrictBootstrap>();
                entry.ConfigureExport(copiedRoot,playerPrefab,npcPrefab,position,rotation,roadName,sourcePath,roadCount,asphaltCount);
                if(!EditorSceneManager.SaveScene(copy))
                    throw new InvalidOperationException("Could not save playable entry in copy.");
                completed=true;
                Debug.Log("[ProceduralWorld] PLAYABLE DISTRICT COPY CREATED: "+destination+
                    "; source "+sourcePath+" preserved; normal Play enabled; build settings unchanged; Full Generate locked.");
                return destination;
            }
            finally
            {
                if(!completed&&copyCreated)
                {
                    if(SceneManager.GetActiveScene().path==destination)
                        EditorSceneManager.OpenScene(sourcePath,OpenSceneMode.Single);
                    if(SceneManager.GetActiveScene().path!=destination)
                        AssetDatabase.DeleteAsset(destination);
                }
            }
        }

        private const string DistrictBuildScopeKey="DeliveryDriver.PlayableDistrict.BuildOutput";
        private const string DistrictBuildProductSuffix=" - District Preview";
        internal static bool CanBuildPlayableDistrict()
        {
            var scene=SceneManager.GetActiveScene();
            return CanPlayDistrict()&&!BuildPipeline.isBuildingPlayer&&SceneManager.sceneCount==1&&
                !scene.isDirty&&IsPlayableDistrictCopyScene(scene);
        }

        private static string BuildSceneListSignature()
        {
            return string.Join("\n",EditorBuildSettings.scenes.Select(s=>s.path+"|"+s.enabled));
        }

        internal static string BuildPlayableDistrictWindows()
        {
            if(!CanBuildPlayableDistrict())
                throw new InvalidOperationException("Open one saved playable district copy in Edit Mode.");
            if(Application.platform!=RuntimePlatform.WindowsEditor||
                !BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone,BuildTarget.StandaloneWindows64)||
                EditorUserBuildSettings.activeBuildTarget!=BuildTarget.StandaloneWindows64)
                throw new InvalidOperationException("Windows x64 build support and active Windows x64 platform are required. No platform switch was performed.");
            if(BuildProfile.GetActiveBuildProfile()!=null)
                throw new InvalidOperationException("Use the Windows platform profile, not a custom active build profile. No profile switch was performed.");

            var scene=SceneManager.GetActiveScene();
            string scenePath=scene.path;
            var entries=scene.GetRootGameObjects().SelectMany(o=>o.GetComponentsInChildren<PlayableDistrictBootstrap>(true)).ToArray();
            if(entries.Length!=1||!entries[0].isActiveAndEnabled)
                throw new InvalidOperationException("Expected exactly one active exported bootstrap.");
            var entry=new SerializedObject(entries[0]);
            var root=entry.FindProperty("districtRoot").objectReferenceValue as GameObject;
            var player=entry.FindProperty("playerPrefab").objectReferenceValue as GameObject;
            var npc=entry.FindProperty("npcPrefab").objectReferenceValue as GameObject;
            string source=entry.FindProperty("sourceScene").stringValue;
            int roads=entry.FindProperty("expectedRoads").intValue,asphalt=entry.FindProperty("expectedAsphalt").intValue;
            if(root==null||root.scene!=scene||root.name!="PW Physical Pilot - Neighborhood and Buildings"||
                !root.activeInHierarchy||player==null||npc==null||
                AssetDatabase.GetAssetPath(player)!=PrefabPath||AssetDatabase.GetAssetPath(npc)!=PreviewNpcPrefab||
                string.IsNullOrEmpty(source)||!source.StartsWith("Assets/ProceduralPilotTests/",StringComparison.Ordinal)||
                (!Path.GetFileNameWithoutExtension(source).StartsWith("RoadRepairPilot_",StringComparison.Ordinal)&&
                 !Path.GetFileNameWithoutExtension(source).StartsWith("GeneratedDistrictPilot_",StringComparison.Ordinal))||
                AssetDatabase.LoadAssetAtPath<SceneAsset>(source)==null||roads<3||asphalt<roads)
                throw new InvalidOperationException("Exported district source or prefab metadata is invalid.");
            var visuals=root.transform.Find("Roads and junction visuals");
            if(visuals==null||root.GetComponentsInChildren<SplineRoad>(false).Count(r=>r.IsUsable)!=roads||
                visuals.GetComponentsInChildren<MeshCollider>(false).Count(c=>c.enabled&&!c.isTrigger&&
                    c.name=="Asphalt"&&c.gameObject.layer==LayerMask.NameToLayer("Road")&&c.sharedMesh!=null)!=asphalt||
                root.GetComponentsInChildren<TerrainCollider>(false).Length!=1)
                throw new InvalidOperationException("Exported structural counts no longer match. Re-export the audited source.");
            if(scene.GetRootGameObjects().Any(o=>o.GetComponentsInChildren<CarController>(true).Length!=0||
                o.GetComponentsInChildren<NpcSpawner>(true).Length!=0||o.GetComponentsInChildren<NpcCarAgent>(true).Length!=0))
                throw new InvalidOperationException("Unexpected preplaced gameplay vehicles or spawner.");
            if(!File.Exists("Assets/Plugins/x86_64/sqlite3.dll")||
                !File.Exists("Assets/StreamingAssets/Database/schema.sql")||
                !File.Exists("Assets/StreamingAssets/Database/seed.sql"))
                throw new InvalidOperationException("Native SQLite plugin or database bootstrap files are missing.");
            if(!string.IsNullOrEmpty(SessionState.GetString(DistrictBuildScopeKey,"")))
                throw new InvalidOperationException("Another district build scope is active.");

            string product=PlayerSettings.productName,company=PlayerSettings.companyName;
            if(string.IsNullOrWhiteSpace(product)||string.IsNullOrWhiteSpace(company)||
                product.EndsWith(DistrictBuildProductSuffix,StringComparison.Ordinal))
                throw new InvalidOperationException("Check the original Player Settings product/company identity before building.");
            string testProduct=product+DistrictBuildProductSuffix;
            string sceneList=BuildSceneListSignature();
            var originalScenes=EditorBuildSettings.scenes;
            string folder=Path.GetFullPath(Path.Combine(Application.dataPath,"..","Builds","PlayableDistrict",
                DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8)));
            Directory.CreateDirectory(folder);
            const string exeName="DeliveryDriverDistrict";
            string exe=Path.Combine(folder,exeName+".exe");
            BuildReport report;
            Debug.Log("[ProceduralWorld] DISTRICT WINDOWS BUILD START: "+scenePath+" -> "+exe+
                "; development x64, no profiler auto-connect, isolated product '"+testProduct+"'.");
            try
            {
                // Exact output-scoped marker for the existing prefab-copy
                // callback. Normal production builds keep that callback.
                SessionState.SetString(DistrictBuildScopeKey,exe);
                PlayerSettings.productName=testProduct;
                report=BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes=new[]{scenePath},
                    locationPathName=exe,
                    target=BuildTarget.StandaloneWindows64,
                    options=BuildOptions.Development|BuildOptions.StrictMode|BuildOptions.CleanBuildCache
                });
            }
            finally
            {
                PlayerSettings.productName=product;
                SessionState.EraseString(DistrictBuildScopeKey);
                if(BuildSceneListSignature()!=sceneList)
                {
                    EditorBuildSettings.scenes=originalScenes;
                    Debug.LogWarning("[ProceduralWorld] Restored scene list changed by a build callback.");
                }
            }
            if(PlayerSettings.productName!=product||PlayerSettings.companyName!=company||
                BuildSceneListSignature()!=sceneList)
                throw new InvalidOperationException("Build settings identity or scene list restoration could not be verified.");
            if(report==null||report.summary.result!=BuildResult.Succeeded||report.summary.totalErrors!=0)
                throw new InvalidOperationException("District build did not succeed: "+(report==null?"no report":report.summary.result.ToString())+
                    ". See Unity Console; do not launch partial files: "+folder);
            string data=Path.Combine(folder,exeName+"_Data");
            string info=Path.Combine(data,"app.info");
            if(!File.Exists(exe)||!Directory.Exists(data)||!File.Exists(Path.Combine(folder,"UnityPlayer.dll"))||
                !File.Exists(Path.Combine(folder,"sqlite3.dll"))||
                !File.Exists(Path.Combine(data,"Plugins","x86_64","sqlite3.dll"))||
                !File.Exists(Path.Combine(data,"StreamingAssets","Database","schema.sql"))||
                !File.Exists(Path.Combine(data,"StreamingAssets","Database","seed.sql")))
                throw new InvalidOperationException("Build output is incomplete. Do not launch: "+folder);
            // Fail closed if the generated Windows player does not expose
            // the separate product identity. The production save must not
            // be used by a district test executable.
            if(!File.Exists(info))
                throw new InvalidOperationException("Cannot verify generated app.info identity. Do not launch: "+folder);
            var identity=File.ReadAllLines(info);
            if(identity.Length<2||identity[0].Trim()!=company||identity[1].Trim()!=testProduct)
                throw new InvalidOperationException("Built product identity did not match isolated preview. Do not launch: "+folder);
            File.WriteAllText(Path.Combine(folder,"RunDistrict.cmd"),
                "@echo off\r\ncd /d \"%~dp0\"\r\nstart \"\" /wait \"%~dp0"+exeName+".exe\" -logFile \"%~dp0Player.log\"\r\n");
            string summary="Scene: "+scenePath+"\nProduct: "+testProduct+
                "\nUnity: "+Application.unityVersion+"\nTarget: Windows x64 Development\nBuild result: "+report.summary.result+
                "\nErrors: "+report.summary.totalErrors+"\nWarnings: "+report.summary.totalWarnings+
                "\nBytes: "+report.summary.totalSize+"\nBuild seconds: "+report.summary.totalTime.TotalSeconds.ToString("F2")+
                "\nOriginal product and scene list restored; runtime acceptance pending.\n";
            File.WriteAllText(Path.Combine(folder,"BuildSummary.txt"),summary);
            Debug.Log("[ProceduralWorld] DISTRICT WINDOWS BUILD READY: "+exe+"; errors "+report.summary.totalErrors+
                ", warnings "+report.summary.totalWarnings+", bytes "+report.summary.totalSize+
                "; isolated identity verified in app.info, original product and scene list restored. "+
                "RunDistrict.cmd writes Player.log. Runtime acceptance pending. Full Generate locked.");
            EditorUtility.RevealInFinder(folder);
            return folder;
        }

        private static bool TryPlayableSpawn(List<SplineRoad> roads,HashSet<SplineRoad> cycleRoads,
            List<MeshCollider> asphalt,TerrainCollider ground,Vehicle car,out Vector3 position,out Quaternion rotation,out SplineRoad selected)
        {
            position=Vector3.zero;rotation=Quaternion.identity;selected=null;
            var asphaltSet=new HashSet<Collider>(asphalt);
            foreach(var road in roads.Where(cycleRoads.Contains).OrderByDescending(r=>r.GetTotalLength()).ThenBy(r=>r.name))
            foreach(bool forward in new[]{true,false})
            {
                float length=road.GetTotalLength();
                for(float station=8f;station<=length-28f;station+=4f)
                {
                    bool valid=true;Vector3 start=default;Quaternion startRotation=default;
                    // Verify a 20m starting lane corridor with the existing
                    // player suspension solve, actual wheel/box sample geometry.
                    for(int offset=0;offset<=20&&valid;offset+=2)
                    {
                        float distance=forward?station+offset:length-station-offset;
                        float t=road.DistanceToT(distance);
                        Vector3 lane=road.GetLanePosition(t,forward);
                        Vector3 heading=Vector3.ProjectOnPlane(road.GetTangent(t)*(forward?1f:-1f),Vector3.up).normalized;
                        if(heading.sqrMagnitude<.99f){valid=false;break;}
                        var q=Quaternion.LookRotation(heading,Vector3.up);
                        var heights=new float[4];float bodySurface=float.NegativeInfinity;
                        bool Surface(Vector3 local,out float y)
                        {
                            Vector3 point=lane+q*new Vector3(local.x,0f,local.z);
                            return AsphaltHeight(asphalt,point,out y)&&
                                ground.Raycast(new Ray(point+Vector3.up*5f,Vector3.down),out RaycastHit hit,10f)&&hit.point.y-y<=.08f;
                        }
                        for(int w=0;w<4;w++)if(!Surface(car.wheels[w],out heights[w])){valid=false;break;}
                        for(int x=-1;x<=1&&valid;x++)for(int z=-1;z<=1&&valid;z++)
                        {
                            if(!Surface(car.center+new Vector3(x*car.size.x*.5f,0f,z*car.size.z*.5f),out float y))valid=false;
                            else bodySurface=Mathf.Max(bodySurface,y);
                        }
                        if(!valid||heights.Max()-heights.Min()>.15f||
                            !TryPilotSuspensionPose(heights,car.compressedContact,car.travel,car.target,out float nominal,out _,out _)||
                            nominal+car.center.y-car.size.y*.5f-bodySurface<.01f){valid=false;break;}
                        var pose=new Vector3(lane.x,nominal,lane.z);
                        if(Physics.OverlapBox(pose+q*car.center,car.size*.5f,q,~0,QueryTriggerInteraction.Ignore)
                            .Any(c=>!asphaltSet.Contains(c))){valid=false;break;}
                        if(offset==0){start=pose;startRotation=q;}
                    }
                    if(valid){position=start;rotation=startRotation;selected=road;return true;}
                }
            }
            return false;
        }

        private static void ObservePlayableDistrict()
        {
            if(!EditorApplication.isPlaying||previewPlayer==null||previewSpawner==null)return;
            if(EditorApplication.isPaused)return;
            double now=EditorApplication.timeSinceStartup;
            // EditorApplication.update is not a one-to-one player-frame event.
            // Count each observed frame once and separate initial loading.
            int frame=Time.frameCount;
            if(frame!=previewLastFrame)
            {
                previewLastFrame=frame;
                float ms=Time.unscaledDeltaTime*1000f;
                if(float.IsFinite(ms)&&ms>0f)
                {
                    if(now-previewStarted<5d)previewWarmupMax=Mathf.Max(previewWarmupMax,ms);
                    else
                    {
                        previewFrameCount++;previewFrameSum+=ms;previewFrameMax=Mathf.Max(previewFrameMax,ms);
                        if(ms>33.33f)previewSlow33++;
                        if(ms>50f)previewSlow50++;
                        if(ms>100f)previewSlow100++;
                    }
                }
            }
            if(now<previewNextSample)return;
            previewNextSample=now+.25;
            previewPlayerDistance+=Vector3.Distance(previewPriorPlayer,previewPlayer.position);
            previewPriorPlayer=previewPlayer.position;
            previewSpawner.CopyDistrictPreviewActiveAgents(previewActive);
            previewLive.Clear();
            foreach(var npc in previewActive)previewLive.Add(npc);
            previewGone.Clear();
            foreach(var npc in previewObserved.Keys)if(!previewLive.Contains(npc))previewGone.Add(npc);
            foreach(var gone in previewGone)previewObserved.Remove(gone);
            previewPeakNpcs=Mathf.Max(previewPeakNpcs,previewActive.Count);
            previewWaiting=previewJunctionWait=previewTrafficWait=previewStationary=0;
            int faults=0;
            foreach(var npc in previewActive)
            {
                if(npc.IsWaitingForTurnaround)previewWaiting++;
                if(npc.IsWaitingAtIntersection)previewJunctionWait++;
                if(npc.IsWaitingInTraffic)previewTrafficWait++;
                if(npc.CurrentSpeedKmh<.5f)previewStationary++;
                if(npc.HasDistrictPreviewFault)faults++;
                if(previewObserved.TryGetValue(npc,out var prior))
                {
                    float delta=Vector3.Distance(prior.position,npc.transform.position);
                    // Discontinuous observations are not credited as driving.
                    if(delta<=12f)
                    {
                        previewNpcDistance+=delta;
                        if(prior.road!=null&&npc.CurrentRoad!=null&&prior.road!=npc.CurrentRoad)previewTransitions++;
                    }
                }
                previewObserved[npc]=new PreviewObservation{position=npc.transform.position,road=npc.CurrentRoad};
            }
            previewFaults=Mathf.Max(previewFaults,faults);
            if(now>=previewNextReport)
            {
                previewNextReport=now+15;
                ReportPlayableDistrict("LIVE");
            }
        }

        private static void ReportPlayableDistrict(string label)
        {
            Debug.Log("[ProceduralWorld] V10 "+label+": "+previewSource+"; elapsed "+
                (EditorApplication.timeSinceStartup-previewStarted).ToString("F1")+"s; player sampled distance "+
                previewPlayerDistance.ToString("F1")+"m; NPC active "+previewSpawner.ActiveNpcCount+", peak "+previewPeakNpcs+
                ", sampled distance "+previewNpcDistance.ToString("F1")+"m, observed road changes "+previewTransitions+
                ", terminal holds "+previewWaiting+", junction waits "+previewJunctionWait+
                ", traffic waits "+previewTrafficWait+", stationary "+previewStationary+
                ", max simultaneous subsurface faults "+previewFaults+
                "; traffic contact enters NPC-NPC "+NpcCarAgent.DistrictPreviewNpcContacts+
                ", NPC-player "+NpcCarAgent.DistrictPreviewPlayerContacts+
                ", max relative "+NpcCarAgent.DistrictPreviewMaxContactSpeed.ToString("F2")+"m/s"+
                ", predictive brake steps "+NpcCarAgent.DistrictPreviewPredictiveBrakeSteps+
                ", saturated safety queries "+NpcCarAgent.DistrictPreviewSaturatedQueries+
                "; observed post-warmup frames "+previewFrameCount+
                ", avg/max "+(previewFrameCount>0?previewFrameSum/previewFrameCount:0f).ToString("F2")+"/"+previewFrameMax.ToString("F2")+
                "ms, >33/50/100ms "+previewSlow33+"/"+previewSlow50+"/"+previewSlow100+
                ", first 5s max "+previewWarmupMax.ToString("F2")+"ms"+
                "; NPC controller per-agent fixed avg/max "+
                (NpcCarAgent.DistrictPreviewFixedSamples>0?NpcCarAgent.DistrictPreviewFixedTotalMs/NpcCarAgent.DistrictPreviewFixedSamples:0d).ToString("F3")+
                "/"+NpcCarAgent.DistrictPreviewFixedMaxMs.ToString("F3")+"ms"+
                "; spawn maintenance avg/max "+
                (previewSpawner.DistrictPreviewMaintenanceSamples>0?previewSpawner.DistrictPreviewMaintenanceTotalMs/previewSpawner.DistrictPreviewMaintenanceSamples:0d).ToString("F3")+
                "/"+previewSpawner.DistrictPreviewMaintenanceMaxMs.ToString("F3")+"ms"+
                "; requested FPS "+Application.targetFrameRate+", VSync count "+QualitySettings.vSyncCount+
                "; "+(previewController!=null?previewController.DistrictPreviewDrivingSummary():"player diagnostics unavailable")+
                "; "+(previewFollow!=null?previewFollow.DistrictCameraSummary():"camera diagnostics unavailable")+
                "; observational telemetry, not automated physical or performance PASS.");
        }

        private static void ClearPlayableObservation()
        {
            EditorApplication.update-=ObservePlayableDistrict;
            previewPlayer=null;previewController=null;previewFollow=null;previewSpawner=null;previewSource=null;previewObserved.Clear();
            previewPlayerDistance=previewNpcDistance=previewFrameMax=previewFrameSum=0f;
            previewFrameCount=previewPeakNpcs=previewTransitions=previewFaults=previewWaiting=0;
            previewJunctionWait=previewTrafficWait=previewStationary=0;
            previewLastFrame=-1;previewSlow33=previewSlow50=previewSlow100=0;previewWarmupMax=0f;
            previewActive.Clear();previewLive.Clear();previewGone.Clear();
        }
    }

    // Operates only on the transient scene supplied by the district build.
    // No asset import, saved scene edits, or project-wide batching changes.
    internal sealed class DistrictCurbVisualBuildProcessor : UnityEditor.Build.IProcessSceneWithReport
    {
        public int callbackOrder => -1000;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            string expected = SessionState.GetString("DeliveryDriver.PlayableDistrict.BuildOutput", "");
            if (report == null || string.IsNullOrEmpty(expected) ||
                !BuildPipeline.isBuildingPlayer ||
                report.summary.platform != BuildTarget.StandaloneWindows64 ||
                !string.Equals(Path.GetFullPath(report.summary.outputPath), Path.GetFullPath(expected),
                    StringComparison.OrdinalIgnoreCase) ||
                !ProceduralWorldPilotDriveCheck.IsPlayableDistrictCopyScene(scene)) return;
            var entries = scene.GetRootGameObjects().SelectMany(o =>
                o.GetComponentsInChildren<PlayableDistrictBootstrap>(true)).ToArray();
            if (entries.Length != 1 || !entries[0].isActiveAndEnabled)
                throw new InvalidOperationException("Expected exactly one district bootstrap in build scene.");
            entries[0].BakeCurbVisualsForDistrictBuild();
        }
    }
}
