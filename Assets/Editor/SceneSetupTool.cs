using System.IO;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>
/// Herramienta de editor: Tools > Generar Escena Pathfinding.
///
/// Construye desde cero una escena de demostración lista para dar Play:
///
///            z=+20  ┌──────────────────────────────────────┐
///                   │   ZONA OBJETIVO (verde)              │
///             z=+8  │      ┌────────┐      ┌────────┐      │
///                   │ OESTE│ BLOQUE │ LODO │ BLOQUE │ESTE  │
///                   │ ═══  │   L    │coste │   R    │ ┐ ┌  │  ← chicane
///                   │laser │        │ alto │        │ └ ┘  │
///            z=-8   │      └────────┘      └────────┘      │
///                   │            JUGADOR (inicio)          │
///            z=-20  └──────────────────────────────────────┘
///                 x=-20                                  x=+20
///
/// - Ruta OESTE: la más corta, con una barrera láser (NavMeshObstacle + carving) que el jugador cierra con 'E'.
/// - Ruta ESTE: más larga (chicane).
/// - Centro: atajo geométrico por LODO (área NavMesh con coste alto): el A* lo evita salvo que sea necesario.
///
/// Genera materiales y el NavMesh como assets en Assets/PathfindingDemo y hace el Bake automáticamente.
/// </summary>
public static class SceneSetupTool
{
    // ------------------------------------------------------------------ Configuración

    const string RootFolder = "Assets/PathfindingDemo";
    const string MaterialsFolder = RootFolder + "/Materials";
    const string ScenePath = RootFolder + "/PathfindingDemo.unity";
    const string NavMeshAssetPath = RootFolder + "/NavMesh-Entorno.asset";

    const string MudAreaName = "Lodo";
    const float MudAreaCost = 6f;

    const float WallHeight = 3f;
    const float HalfSize = 20f; // suelo de 40 x 40

    static readonly Vector3 PlayerStart = new Vector3(0f, 0f, -17f);

    // ------------------------------------------------------------------ Menú

    [MenuItem("Tools/Generar Escena Pathfinding")]
    public static void Generate()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            EditorUtility.DisplayDialog("Generar Escena Pathfinding", "Sal del modo Play antes de generar la escena.", "OK");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            return;

        if (File.Exists(ScenePath) &&
            !EditorUtility.DisplayDialog("Generar Escena Pathfinding",
                $"Ya existe '{ScenePath}'. ¿Quieres sobrescribirla?", "Sobrescribir", "Cancelar"))
            return;

        try
        {
            EditorUtility.DisplayProgressBar("Generar Escena Pathfinding", "Preparando assets...", 0.1f);
            EnsureFolder(RootFolder);
            EnsureFolder(MaterialsFolder);

            int mudArea = EnsureNavMeshArea(MudAreaName, MudAreaCost);
            var mats = new DemoMaterials();

            EditorUtility.DisplayProgressBar("Generar Escena Pathfinding", "Construyendo escena...", 0.3f);
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            NavMeshSurface surface = BuildEnvironment(mats, mudArea);
            DynamicHazardToggle barrier = BuildLaserBarrier(mats);
            GameObject player = BuildPlayer(mats);
            SetupCamera(player.transform);

            var guardsRoot = new GameObject("Guardias");
            var waypointsRoot = new GameObject("Waypoints");

            BuildGuard("Guardia_Oeste", new Vector3(-10f, 0f, -15f), mats, player.transform,
                new Color(0.1f, 0.85f, 1f), guardsRoot.transform, waypointsRoot.transform,
                new Vector3(-10f, 0f, -15f),
                new Vector3(-10f, 0f, 15f));

            GameObject guardEast = BuildGuard("Guardia_Este", new Vector3(16f, 0f, -15f), mats, player.transform,
                new Color(1f, 0.35f, 0.9f), guardsRoot.transform, waypointsRoot.transform,
                new Vector3(16f, 0f, -15f),
                new Vector3(17f, 0f, 14f),
                new Vector3(6f, 0f, 16f));

            EditorUtility.DisplayProgressBar("Generar Escena Pathfinding", "Bake del NavMesh...", 0.7f);
            bool baked = BakeNavMesh(surface);

            EditorUtility.DisplayProgressBar("Generar Escena Pathfinding", "Guardando escena...", 0.9f);
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene, ScenePath);
            AddSceneToBuildSettings(ScenePath);
            AssetDatabase.SaveAssets();

            Selection.activeGameObject = guardEast;
            LogInstructions(baked, mudArea, barrier);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }
    }

    // ------------------------------------------------------------------ Entorno

    static NavMeshSurface BuildEnvironment(DemoMaterials mats, int mudArea)
    {
        var env = new GameObject("Entorno");

        // NavMeshSurface: genera el NavMesh a partir de los colliders del entorno.
        var surface = env.AddComponent<NavMeshSurface>();
        surface.collectObjects = CollectObjects.All;
        surface.useGeometry = NavMeshCollectGeometry.PhysicsColliders;

        // Suelo 40 x 40 (un Plane mide 10 x 10 con escala 1).
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        floor.name = "Suelo";
        floor.transform.SetParent(env.transform, false);
        floor.transform.localScale = new Vector3(HalfSize / 5f, 1f, HalfSize / 5f);
        floor.GetComponent<Renderer>().sharedMaterial = mats.Floor;
        floor.isStatic = true;

        var walls = new GameObject("Muros").transform;
        walls.SetParent(env.transform, false);

        // Perímetro.
        float edge = HalfSize + 0.5f;
        CreateBlock("Muro_Norte", walls, new Vector3(0f, 0f, edge), new Vector3(HalfSize * 2f + 2f, WallHeight, 1f), mats.Wall);
        CreateBlock("Muro_Sur", walls, new Vector3(0f, 0f, -edge), new Vector3(HalfSize * 2f + 2f, WallHeight, 1f), mats.Wall);
        CreateBlock("Muro_Este", walls, new Vector3(edge, 0f, 0f), new Vector3(1f, WallHeight, HalfSize * 2f), mats.Wall);
        CreateBlock("Muro_Oeste", walls, new Vector3(-edge, 0f, 0f), new Vector3(1f, WallHeight, HalfSize * 2f), mats.Wall);

        // Bloques centrales que separan los tres carriles (oeste | lodo | este). Ocupan z ∈ [-8, 8].
        CreateBlock("Bloque_Izquierdo", walls, new Vector3(-9f, 0f, 0f), new Vector3(10f, WallHeight, 16f), mats.Wall);
        CreateBlock("Bloque_Derecho", walls, new Vector3(9f, 0f, 0f), new Vector3(10f, WallHeight, 16f), mats.Wall);

        // Chicane en el pasillo este (lo hace más largo que el oeste).
        CreateBlock("Chicane_1", walls, new Vector3(18.25f, 0f, -3f), new Vector3(3.5f, WallHeight, 1f), mats.Wall);
        CreateBlock("Chicane_2", walls, new Vector3(15.75f, 0f, 3f), new Vector3(3.5f, WallHeight, 1f), mats.Wall);

        // Columnas de cobertura para romper la línea de visión de los guardias.
        CreateBlock("Columna_Sur", walls, new Vector3(6f, 0f, -12f), new Vector3(2f, WallHeight, 2f), mats.Wall);
        CreateBlock("Columna_Norte", walls, new Vector3(-6f, 0f, 12f), new Vector3(2f, WallHeight, 2f), mats.Wall);

        // Terreno difícil: volumen modificador (sin escala, para que 'size' esté en metros) + plano visual.
        var mud = new GameObject("Lodo_Area");
        mud.transform.SetParent(env.transform, false);
        var volume = mud.AddComponent<NavMeshModifierVolume>();
        volume.center = new Vector3(0f, 0.5f, 0f);
        volume.size = new Vector3(8f, 2f, 16f);
        volume.area = mudArea >= 0 ? mudArea : 0;

        GameObject mudVisual = CreateFlatPlane("Lodo_Visual", mud.transform, Vector3.zero, new Vector2(8f, 16f), mats.Mud);
        mudVisual.transform.localPosition = new Vector3(0f, 0.02f, 0f);

        // Zona objetivo (solo visual).
        var goal = new GameObject("ZonaObjetivo");
        goal.transform.SetParent(env.transform, false);
        goal.transform.localPosition = new Vector3(0f, 0f, 16f);
        CreateFlatPlane("Objetivo_Visual", goal.transform, new Vector3(0f, 0.02f, 0f), new Vector2(8f, 6f), mats.Goal);

        return surface;
    }

    // ------------------------------------------------------------------ Barrera dinámica

    static DynamicHazardToggle BuildLaserBarrier(DemoMaterials mats)
    {
        // Pasillo oeste: x ∈ [-20, -14]; la barrera lo cruza en z = 0.
        var root = new GameObject("BarreraLaser");
        root.transform.position = new Vector3(-17f, 0f, 0f);

        // Se excluye del Bake: su bloqueo lo hace SOLO el NavMeshObstacle en tiempo real (carving).
        var ignore = root.AddComponent<NavMeshModifier>();
        ignore.ignoreFromBuild = true;

        // El obstáculo se añade ANTES que DynamicHazardToggle para que su Reset() lo reutilice.
        var obstacle = root.AddComponent<NavMeshObstacle>();
        obstacle.shape = NavMeshObstacleShape.Box;
        obstacle.center = new Vector3(0f, WallHeight * 0.5f, 0f);
        obstacle.size = new Vector3(6.2f, WallHeight, 0.6f);
        obstacle.carving = true;
        obstacle.carveOnlyStationary = true;

        // Láser visual + collider sólido (bloquea al jugador y la visión).
        GameObject laser = GameObject.CreatePrimitive(PrimitiveType.Cube);
        laser.name = "Laser_Visual";
        laser.transform.SetParent(root.transform, false);
        laser.transform.localPosition = new Vector3(0f, 1.3f, 0f);
        laser.transform.localScale = new Vector3(6f, 2.6f, 0.15f);
        laser.GetComponent<Renderer>().sharedMaterial = mats.Laser;

        // Postes decorativos (siempre visibles, así se ve dónde está la barrera aunque esté abierta).
        foreach (float x in new[] { -3f, 3f })
        {
            GameObject post = GameObject.CreatePrimitive(PrimitiveType.Cube);
            post.name = "Poste";
            post.transform.SetParent(root.transform, false);
            post.transform.localPosition = new Vector3(x, WallHeight * 0.5f, 0f);
            post.transform.localScale = new Vector3(0.4f, WallHeight, 0.4f);
            post.GetComponent<Renderer>().sharedMaterial = mats.Post;
            Object.DestroyImmediate(post.GetComponent<Collider>());
        }

        var toggle = root.AddComponent<DynamicHazardToggle>();
        var so = new SerializedObject(toggle);
        so.FindProperty("startActive").boolValue = false; // empieza abierta: el jugador la cierra con 'E'
        so.FindProperty("obstacle").objectReferenceValue = obstacle;
        SetObjectArray(so.FindProperty("visuals"), laser);
        SetObjectArray(so.FindProperty("blockingColliders"), laser.GetComponent<Collider>());
        so.ApplyModifiedPropertiesWithoutUndo();

        return toggle;
    }

    // ------------------------------------------------------------------ Jugador y cámara

    static GameObject BuildPlayer(DemoMaterials mats)
    {
        var player = new GameObject("Player") { tag = "Player" };
        player.transform.position = PlayerStart;

        var cc = player.AddComponent<CharacterController>();
        cc.center = new Vector3(0f, 1f, 0f);
        cc.height = 2f;
        cc.radius = 0.5f;
        cc.stepOffset = 0.3f;

        // El CharacterController es un collider: no debe "hornearse" en el NavMesh.
        player.AddComponent<NavMeshModifier>().ignoreFromBuild = true;

        GameObject body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        body.name = "Cuerpo";
        body.transform.SetParent(player.transform, false);
        body.transform.localPosition = new Vector3(0f, 1f, 0f);
        body.GetComponent<Renderer>().sharedMaterial = mats.Player;
        Object.DestroyImmediate(body.GetComponent<Collider>());

        CreateVisor(player.transform, mats.Visor);

        var controller = player.AddComponent<PlayerController>();
        var so = new SerializedObject(controller);
        so.FindProperty("moveSpeed").floatValue = 5.5f;
        so.FindProperty("interactRange").floatValue = 4f;
        so.ApplyModifiedPropertiesWithoutUndo();

        return player;
    }

    static void SetupCamera(Transform player)
    {
        Camera cam = Object.FindAnyObjectByType<Camera>();
        if (cam == null)
        {
            var camGO = new GameObject("Main Camera") { tag = "MainCamera" };
            cam = camGO.AddComponent<Camera>();
            camGO.AddComponent<AudioListener>();
        }

        cam.fieldOfView = 50f;
        cam.nearClipPlane = 0.3f;
        cam.farClipPlane = 200f;

        var follow = cam.gameObject.AddComponent<IsometricCameraFollow>();
        follow.Target = player;
        follow.SnapToTarget();

        // Asigna la cámara al PlayerController (movimiento relativo a la cámara).
        var pc = player.GetComponent<PlayerController>();
        if (pc != null)
        {
            var so = new SerializedObject(pc);
            so.FindProperty("cameraTransform").objectReferenceValue = cam.transform;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        // Luz direccional por defecto: algo más inclinada para sombras legibles.
        Light sun = Object.FindAnyObjectByType<Light>();
        if (sun != null && sun.type == LightType.Directional)
            sun.transform.rotation = Quaternion.Euler(55f, -30f, 0f);
    }

    // ------------------------------------------------------------------ Guardias

    static GameObject BuildGuard(string name, Vector3 position, DemoMaterials mats, Transform player, Color pathColor,
                                 Transform guardsRoot, Transform waypointsRoot, params Vector3[] waypointPositions)
    {
        var guard = new GameObject(name);
        guard.transform.SetParent(guardsRoot, false);
        guard.transform.position = position;
        guard.AddComponent<NavMeshModifier>().ignoreFromBuild = true;

        // Cuerpo rojo con collider (bloquea la visión de otros guardias y empuja al jugador).
        GameObject body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        body.name = "Cuerpo";
        body.transform.SetParent(guard.transform, false);
        body.transform.localPosition = new Vector3(0f, 1f, 0f);
        body.GetComponent<Renderer>().sharedMaterial = mats.Guard;

        CreateVisor(guard.transform, mats.Visor);

        // Indicador de estado (esfera + luz) que GuardAI colorea: verde / amarillo / rojo.
        GameObject indicator = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        indicator.name = "Indicador_Estado";
        indicator.transform.SetParent(guard.transform, false);
        indicator.transform.localPosition = new Vector3(0f, 2.35f, 0f);
        indicator.transform.localScale = Vector3.one * 0.4f;
        indicator.GetComponent<Renderer>().sharedMaterial = mats.Indicator;
        Object.DestroyImmediate(indicator.GetComponent<Collider>());

        var lightGO = new GameObject("Luz_Estado");
        lightGO.transform.SetParent(guard.transform, false);
        lightGO.transform.localPosition = new Vector3(0f, 2.7f, 0f);
        var light = lightGO.AddComponent<Light>();
        light.type = LightType.Point;
        light.range = 5f;
        light.intensity = 3f;
        light.color = Color.green;
        light.shadows = LightShadows.None;

        // NavMeshAgent (A* sobre el NavMesh).
        var agent = guard.AddComponent<NavMeshAgent>();
        agent.radius = 0.5f;
        agent.height = 2f;
        agent.baseOffset = 0f;
        agent.speed = 2.5f;
        agent.angularSpeed = 360f;
        agent.acceleration = 12f;
        agent.stoppingDistance = 0.3f;
        agent.autoBraking = true;

        // LineRenderer + PathVisualizer.
        var line = guard.AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.widthMultiplier = 1f;
        line.startWidth = 0.15f;
        line.endWidth = 0.15f;
        line.numCornerVertices = 4;
        line.numCapVertices = 4;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.positionCount = 0;
        line.sharedMaterial = mats.PathLine;

        var visualizer = guard.AddComponent<PathVisualizer>();
        var vso = new SerializedObject(visualizer);
        vso.FindProperty("lineMaterial").objectReferenceValue = mats.PathLine;
        vso.FindProperty("lineWidth").floatValue = 0.15f;
        vso.FindProperty("completeColor").colorValue = pathColor;
        vso.ApplyModifiedPropertiesWithoutUndo();

        // Waypoints de patrulla.
        var wpRoot = new GameObject("WP_" + name).transform;
        wpRoot.SetParent(waypointsRoot, false);
        var waypoints = new Transform[waypointPositions.Length];
        for (int i = 0; i < waypointPositions.Length; i++)
        {
            var wp = new GameObject($"{name}_WP{i}");
            wp.transform.SetParent(wpRoot, false);
            wp.transform.position = waypointPositions[i];
            waypoints[i] = wp.transform;
        }

        // GuardAI.
        var ai = guard.AddComponent<GuardAI>();
        var so = new SerializedObject(ai);
        SetObjectArray(so.FindProperty("waypoints"), waypoints);
        so.FindProperty("player").objectReferenceValue = player;
        so.FindProperty("patrolSpeed").floatValue = 2.5f;
        so.FindProperty("chaseSpeed").floatValue = 4.5f; // algo más lento que el jugador: se le puede despistar
        so.FindProperty("visionMask").intValue = ~(1 << 2); // todo menos "Ignore Raycast"
        SetObjectArray(so.FindProperty("statusRenderers"), indicator.GetComponent<Renderer>());
        so.FindProperty("statusLight").objectReferenceValue = light;
        so.FindProperty("showVisionCone").boolValue = true;
        so.FindProperty("coneMaterial").objectReferenceValue = mats.VisionCone;
        so.ApplyModifiedPropertiesWithoutUndo();

        return guard;
    }

    // ------------------------------------------------------------------ NavMesh

    /// <summary>Hace el Bake del NavMeshSurface y guarda el resultado como asset para que persista con la escena.</summary>
    static bool BakeNavMesh(NavMeshSurface surface)
    {
        try
        {
            surface.BuildNavMesh();
        }
        catch (System.Exception e)
        {
            Debug.LogException(e);
            return false;
        }

        if (surface.navMeshData == null) return false;

        if (AssetDatabase.LoadAssetAtPath<NavMeshData>(NavMeshAssetPath) != null)
            AssetDatabase.DeleteAsset(NavMeshAssetPath);

        AssetDatabase.CreateAsset(surface.navMeshData, NavMeshAssetPath);
        EditorUtility.SetDirty(surface);
        return true;
    }

    /// <summary>
    /// Busca (o crea en el primer hueco libre) un área de navegación con nombre y coste en
    /// ProjectSettings/NavMeshAreas.asset. Devuelve su índice o -1 si no se pudo.
    /// </summary>
    static int EnsureNavMeshArea(string areaName, float cost)
    {
        Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/NavMeshAreas.asset");
        if (assets == null || assets.Length == 0 || assets[0] == null)
        {
            Debug.LogWarning("[SceneSetupTool] No se pudo abrir ProjectSettings/NavMeshAreas.asset.");
            return -1;
        }

        var so = new SerializedObject(assets[0]);
        SerializedProperty areas = so.FindProperty("areas");
        if (areas == null || !areas.isArray)
        {
            Debug.LogWarning("[SceneSetupTool] Formato inesperado de NavMeshAreas.asset.");
            return -1;
        }

        int index = -1;
        for (int i = 0; i < areas.arraySize; i++)
        {
            if (areas.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue == areaName)
            {
                index = i;
                break;
            }
        }

        // 0..2 son las áreas integradas (Walkable, Not Walkable, Jump).
        if (index < 0)
        {
            for (int i = 3; i < areas.arraySize; i++)
            {
                if (string.IsNullOrEmpty(areas.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0)
        {
            Debug.LogWarning("[SceneSetupTool] No hay huecos libres en las áreas de NavMesh.");
            return -1;
        }

        SerializedProperty element = areas.GetArrayElementAtIndex(index);
        element.FindPropertyRelative("name").stringValue = areaName;
        element.FindPropertyRelative("cost").floatValue = cost;
        so.ApplyModifiedPropertiesWithoutUndo();
        AssetDatabase.SaveAssets();
        return index;
    }

    // ------------------------------------------------------------------ Utilidades de construcción

    static GameObject CreateBlock(string name, Transform parent, Vector3 groundCenter, Vector3 size, Material mat)
    {
        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = groundCenter + Vector3.up * (size.y * 0.5f);
        go.transform.localScale = size;
        go.GetComponent<Renderer>().sharedMaterial = mat;
        go.isStatic = true;
        return go;
    }

    /// <summary>Plano visual sin collider (no afecta a física ni al Bake).</summary>
    static GameObject CreateFlatPlane(string name, Transform parent, Vector3 localPos, Vector2 sizeMeters, Material mat)
    {
        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Plane);
        go.name = name;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        go.transform.localScale = new Vector3(sizeMeters.x / 10f, 1f, sizeMeters.y / 10f);
        go.GetComponent<Renderer>().sharedMaterial = mat;
        Object.DestroyImmediate(go.GetComponent<Collider>());
        return go;
    }

    static void CreateVisor(Transform parent, Material mat)
    {
        GameObject visor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        visor.name = "Visor";
        visor.transform.SetParent(parent, false);
        visor.transform.localPosition = new Vector3(0f, 1.55f, 0.4f);
        visor.transform.localScale = new Vector3(0.6f, 0.18f, 0.25f);
        visor.GetComponent<Renderer>().sharedMaterial = mat;
        Object.DestroyImmediate(visor.GetComponent<Collider>());
    }

    static void SetObjectArray(SerializedProperty prop, params Object[] values)
    {
        if (prop == null || !prop.isArray)
        {
            Debug.LogError("[SceneSetupTool] Propiedad serializada no encontrada o no es un array.");
            return;
        }

        prop.arraySize = values.Length;
        for (int i = 0; i < values.Length; i++)
            prop.GetArrayElementAtIndex(i).objectReferenceValue = values[i];
    }

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
        string leaf = Path.GetFileName(path);
        if (!string.IsNullOrEmpty(parent) && !AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, leaf);
    }

    static void AddSceneToBuildSettings(string scenePath)
    {
        var scenes = EditorBuildSettings.scenes;
        foreach (var s in scenes)
            if (s.path == scenePath) return;

        var list = new System.Collections.Generic.List<EditorBuildSettingsScene>(scenes)
        {
            new EditorBuildSettingsScene(scenePath, true)
        };
        EditorBuildSettings.scenes = list.ToArray();
    }

    static void LogInstructions(bool baked, int mudArea, DynamicHazardToggle barrier)
    {
        if (baked)
        {
            Debug.Log($"[SceneSetupTool] Escena generada y NavMesh horneado: {ScenePath}\n" +
                      $"NavMesh guardado en {NavMeshAssetPath}. ¡Lista para dar Play!");
        }
        else
        {
            Debug.LogWarning("[SceneSetupTool] La escena se generó pero el Bake automático FALLÓ.\n" +
                             "Selecciona el objeto 'Entorno' > componente NavMeshSurface > botón 'Bake' y guarda la escena.");
        }

        if (mudArea < 0)
        {
            Debug.LogWarning("[SceneSetupTool] No se pudo crear el área 'Lodo'. Créala en Window > AI > Navigation > Areas " +
                             $"(coste {MudAreaCost}), asígnala al NavMeshModifierVolume de 'Lodo_Area' y vuelve a hacer Bake.");
        }

        Debug.Log("[SceneSetupTool] CONTROLES:WASD/flechas = mover · E = cerrar/abrir la barrera láser (pasillo oeste).\n" +
                  "DEMO: 1) Observa la línea cian de 'Guardia_Oeste' usando el pasillo oeste. " +
                  "2) Acércate a la barrera y pulsa E: la ruta se recalcula al instante por el pasillo este (evita el lodo por su coste). " +
                  "3) Pulsa E otra vez: vuelve al atajo. " +
                  $"4) Baja el coste del área '{MudAreaName}' a 1 en Window > AI > Navigation > Areas y verás que el A* atraviesa el lodo.",
                  barrier);
    }

    // ------------------------------------------------------------------ Materiales

    sealed class DemoMaterials
    {
        public readonly Material Floor = GetOrCreateMaterial("Suelo", new Color(0.55f, 0.57f, 0.6f));
        public readonly Material Wall = GetOrCreateMaterial("Muro", new Color(0.25f, 0.27f, 0.32f));
        public readonly Material Mud = GetOrCreateMaterial("Lodo", new Color(0.36f, 0.25f, 0.13f));
        public readonly Material Goal = GetOrCreateMaterial("Objetivo", new Color(0.2f, 0.75f, 0.3f), 0.6f);
        public readonly Material Player = GetOrCreateMaterial("Jugador", new Color(0.15f, 0.4f, 1f));
        public readonly Material Guard = GetOrCreateMaterial("Guardia", new Color(0.85f, 0.12f, 0.12f));
        public readonly Material Visor = GetOrCreateMaterial("Visor", new Color(0.08f, 0.08f, 0.1f));
        public readonly Material Indicator = GetOrCreateMaterial("Indicador", Color.green, 1.5f);
        public readonly Material Laser = GetOrCreateMaterial("Laser", new Color(1f, 0.1f, 0.1f), 3f);
        public readonly Material Post = GetOrCreateMaterial("Poste", new Color(0.15f, 0.15f, 0.15f));
        public readonly Material PathLine = GetOrCreateVertexColorMaterial("LineaRuta");
        public readonly Material VisionCone = GetOrCreateVertexColorMaterial("ConoVision");
    }

    /// <summary>
    /// Elige el shader Lit según el pipeline activo para evitar materiales rosas:
    /// URP -> "Universal Render Pipeline/Lit", HDRP -> "HDRP/Lit", Built-in -> "Standard".
    /// </summary>
    static Shader FindLitShader()
    {
        RenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline;
        Shader shader;

        if (pipeline != null)
        {
            string pipelineType = pipeline.GetType().Name;
            shader = pipelineType.Contains("HDRenderPipeline")
                ? Shader.Find("HDRP/Lit")
                : Shader.Find("Universal Render Pipeline/Lit");
        }
        else
        {
            shader = Shader.Find("Standard");
        }

        if (shader == null)
        {
            Debug.LogWarning($"[SceneSetupTool] No se encontró el shader Lit para el pipeline " +
                             $"'{(pipeline != null ? pipeline.GetType().Name : "Built-in")}'. Se usa uno de respaldo.");
            shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        }
        return shader;
    }

    /// <summary>Carga o crea un material como asset (los materiales en memoria se perderían al guardar la escena).</summary>
    static Material GetOrCreateMaterial(string name, Color color, float emission = 0f)
    {
        string path = $"{MaterialsFolder}/{name}.mat";
        Shader shader = FindLitShader();

        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, path);
        }
        else if (shader != null && mat.shader != shader)
        {
            mat.shader = shader;
        }

        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);

        if (emission > 0f && mat.HasProperty("_EmissionColor"))
        {
            mat.EnableKeyword("_EMISSION");
            mat.SetColor("_EmissionColor", color * emission);
            mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        }

        EditorUtility.SetDirty(mat);
        return mat;
    }

    /// <summary>
    /// Material unlit, transparente y con color por vértice (LineRenderer de la ruta y cono de visión).
    /// "Sprites/Default" funciona igual en Built-in y en URP.
    /// </summary>
    static Material GetOrCreateVertexColorMaterial(string name)
    {
        string path = $"{MaterialsFolder}/{name}.mat";
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat != null) return mat;

        Shader shader = Shader.Find("Sprites/Default");
        if (shader == null)
        {
            Debug.LogWarning($"[SceneSetupTool] Shader 'Sprites/Default' no encontrado para '{name}'.");
            return null;
        }

        mat = new Material(shader);
        AssetDatabase.CreateAsset(mat, path);
        return mat;
    }
}
