using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// IA de guardia basada en una Máquina de Estados Finitos (FSM) sobre un NavMeshAgent.
///
///   PATROL (verde)  --ve al jugador-->               CHASE (rojo)
///   CHASE  (rojo)   --lo pierde de vista-->          ALERT (amarillo): va a la última posición conocida
///   ALERT (amarillo)--llega y mira alrededor 3 s-->  PATROL
///   ALERT (amarillo)--vuelve a verlo-->              CHASE
///
/// Detección: distancia + ángulo del cono de visión + raycast (Linecast) para no ver a través de paredes.
/// El NavMeshAgent calcula las rutas con A* sobre el NavMesh; cuando una <see cref="DynamicHazardToggle"/>
/// cambia el NavMesh (carving), el guardia fuerza un recálculo para que se vea en tiempo real.
/// </summary>
[RequireComponent(typeof(NavMeshAgent))]
public class GuardAI : MonoBehaviour
{
    public enum GuardState { Patrol, Alert, Chase }

    // ------------------------------------------------------------------ Inspector

    [Header("Patrulla")]
    [SerializeField] Transform[] waypoints = new Transform[0];
    [SerializeField, Min(0f)] float patrolSpeed = 2.5f;
    [Tooltip("Pausa en cada waypoint antes de ir al siguiente (segundos).")]
    [SerializeField, Min(0f)] float waypointWaitTime = 0.5f;

    [Header("Visión")]
    [Tooltip("Si es null se busca por tag al iniciar.")]
    [SerializeField] Transform player;
    [SerializeField] string playerTag = "Player";
    [SerializeField, Min(0f)] float viewDistance = 12f;
    [SerializeField, Range(1f, 360f)] float viewAngle = 110f;
    [Tooltip("Altura de los 'ojos' del guardia sobre su pivote.")]
    [SerializeField] float eyeHeight = 1.6f;
    [Tooltip("Altura del punto del jugador al que se apunta el raycast (pecho).")]
    [SerializeField] float playerTargetHeight = 1.0f;
    [Tooltip("Capas que bloquean la visión (paredes, barreras). Debe incluir también la capa del jugador.")]
    [SerializeField] LayerMask visionMask = ~0;
    [Tooltip("Radio en el que el guardia 'siente' al jugador aunque esté a su espalda (0 = desactivado). También requiere línea de visión libre.")]
    [SerializeField, Min(0f)] float proximitySenseRadius = 1.5f;

    [Header("Persecución")]
    [SerializeField, Min(0f)] float chaseSpeed = 5f;
    [Tooltip("Cada cuánto se actualiza el destino mientras persigue (segundos). 0 = cada frame.")]
    [SerializeField, Min(0f)] float chaseRepathInterval = 0.1f;
    [Tooltip("Tiempo sin ver al jugador antes de pasar a Alerta. Evita parpadeos al pasar tras una columna.")]
    [SerializeField, Min(0f)] float loseSightGraceTime = 0.4f;

    [Header("Alerta / Investigación")]
    [SerializeField, Min(0f)] float alertSpeed = 3.5f;
    [Tooltip("Tiempo mirando alrededor en la última posición conocida.")]
    [SerializeField, Min(0f)] float lookAroundDuration = 3f;
    [Tooltip("Amplitud del giro a cada lado al mirar alrededor (grados).")]
    [SerializeField, Range(0f, 180f)] float lookAroundAngle = 70f;
    [Tooltip("Ciclos de 'izquierda-derecha' por segundo.")]
    [SerializeField, Min(0.01f)] float lookAroundFrequency = 0.5f;
    [Tooltip("Tiempo máximo intentando llegar a la última posición (por si es inalcanzable).")]
    [SerializeField, Min(0f)] float maxInvestigateTravelTime = 15f;

    [Header("Indicadores de estado")]
    [Tooltip("Renderers cuyo material cambia de color según el estado.")]
    [SerializeField] Renderer[] statusRenderers = new Renderer[0];
    [SerializeField] Light statusLight;
    [SerializeField] Color patrolColor = Color.green;
    [SerializeField] Color alertColor = Color.yellow;
    [SerializeField] Color chaseColor = Color.red;
    [Tooltip("Además del color base, aplica emisión (se ve mejor en vídeo).")]
    [SerializeField] bool useEmission = true;
    [SerializeField, Min(0f)] float emissionIntensity = 1.5f;

    [Header("Cono de visión visible en juego (Game View)")]
    [Tooltip("Dibuja una malla procedural semitransparente con el campo de visión, coloreada según el estado.")]
    [SerializeField] bool showVisionCone = true;
    [SerializeField, Range(4, 128)] int coneSegments = 40;
    [Tooltip("Altura del cono sobre el suelo (evita z-fighting).")]
    [SerializeField] float coneHeightOffset = 0.06f;
    [SerializeField, Range(0f, 1f)] float coneAlpha = 0.22f;
    [Tooltip("Opacidad mientras el guardia VE al jugador.")]
    [SerializeField, Range(0f, 1f)] float coneAlphaSeeing = 0.45f;
    [Tooltip("Recorta el cono contra las paredes con un raycast por segmento (muestra la visión real).")]
    [SerializeField] bool coneOcclusion = true;
    [Tooltip("Material transparente que use color por vértice (p.ej. Sprites/Default). Si es null se crea uno.")]
    [SerializeField] Material coneMaterial;

    [Header("Recálculo dinámico")]
    [Tooltip("Al cambiar una barrera, fuerza SetDestination para que el A* se recalcule con el NavMesh nuevo.")]
    [SerializeField] bool repathOnHazardChange = true;
    [Tooltip("Espera tras el cambio para que el carving se aplique al NavMesh antes de recalcular.")]
    [SerializeField, Min(0f)] float hazardRepathDelay = 0.1f;

    [Header("Debug")]
    [SerializeField] bool logStateChanges = true;

    // ------------------------------------------------------------------ Estado público

    public GuardState CurrentState { get; private set; } = GuardState.Patrol;
    public bool CanSeePlayer { get; private set; }
    public Vector3 LastKnownPlayerPosition { get; private set; }

    // ------------------------------------------------------------------ Privados

    static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");   // URP / HDRP
    static readonly int ColorId = Shader.PropertyToID("_Color");           // Built-in
    static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

    const float ArriveTolerance = 0.25f;

    NavMeshAgent agent;
    readonly List<Material> statusMaterials = new List<Material>();
    readonly RaycastHit[] visionHits = new RaycastHit[16];

    int currentWaypoint;
    float waypointWaitTimer;
    float lastSeenTime = float.NegativeInfinity;
    float chaseRepathTimer;
    float stateEnterTime;

    bool isLookingAround;
    float lookAroundTimer;
    float lookAroundBaseYaw;

    Coroutine pendingRepath;

    // Cono de visión (malla procedural).
    Mesh coneMesh;
    MeshRenderer coneRenderer;
    Material runtimeConeMaterial;
    Vector3[] coneVertices;
    Color[] coneColors;
    int builtConeSegments = -1;

    // ------------------------------------------------------------------ Ciclo de vida

    void Awake()
    {
        agent = GetComponent<NavMeshAgent>();

        // Instancias de material propias para no teñir a todos los objetos que comparten el material.
        foreach (var r in statusRenderers)
        {
            if (r != null) statusMaterials.Add(r.material);
        }

        CreateVisionCone();
    }

    void LateUpdate()
    {
        UpdateVisionCone();
    }

    void OnEnable()
    {
        DynamicHazardToggle.AnyStateChanged += OnHazardChanged;
    }

    void OnDisable()
    {
        DynamicHazardToggle.AnyStateChanged -= OnHazardChanged;
        pendingRepath = null;
    }

    void Start()
    {
        if (player == null) TryFindPlayer();

        if (!agent.isOnNavMesh)
            Debug.LogWarning($"[{nameof(GuardAI)}] '{name}' no está sobre un NavMesh. ¿Has hecho Bake en el NavMeshSurface?", this);

        if (waypoints == null || waypoints.Length == 0)
            Debug.LogWarning($"[{nameof(GuardAI)}] '{name}' no tiene waypoints: se quedará quieto en Patrulla.", this);

        currentWaypoint = GetNearestWaypointIndex();
        EnterState(GuardState.Patrol, force: true);
    }

    void OnDestroy()
    {
        foreach (var m in statusMaterials)
            if (m != null) Destroy(m);

        if (coneMesh != null) Destroy(coneMesh);
        if (runtimeConeMaterial != null) Destroy(runtimeConeMaterial);
    }

    void Update()
    {
        if (agent == null || !agent.isOnNavMesh) return;

        CanSeePlayer = CheckPlayerVisible();
        if (CanSeePlayer)
        {
            LastKnownPlayerPosition = player.position;
            lastSeenTime = Time.time;
        }

        switch (CurrentState)
        {
            case GuardState.Patrol: UpdatePatrol(); break;
            case GuardState.Alert:  UpdateAlert();  break;
            case GuardState.Chase:  UpdateChase();  break;
        }
    }

    // ------------------------------------------------------------------ FSM

    void EnterState(GuardState newState, bool force = false)
    {
        if (!force && newState == CurrentState) return;

        GuardState previous = CurrentState;
        CurrentState = newState;
        stateEnterTime = Time.time;

        // Limpieza común: deja el agente en un estado "normal".
        StopLookingAround();
        if (agent.isOnNavMesh) agent.isStopped = false;

        switch (newState)
        {
            case GuardState.Patrol:
                agent.speed = patrolSpeed;
                waypointWaitTimer = 0f;
                currentWaypoint = GetNearestWaypointIndex();
                GoToCurrentWaypoint();
                break;

            case GuardState.Alert:
                agent.speed = alertSpeed;
                SetDestinationSafe(LastKnownPlayerPosition);
                break;

            case GuardState.Chase:
                agent.speed = chaseSpeed;
                chaseRepathTimer = 0f;
                if (player != null) SetDestinationSafe(player.position);
                break;
        }

        ApplyStateColor();

        if (logStateChanges && !force)
            Debug.Log($"[{nameof(GuardAI)}] '{name}': {previous} -> {newState}", this);
    }

    void UpdatePatrol()
    {
        if (CanSeePlayer)
        {
            EnterState(GuardState.Chase);
            return;
        }

        if (waypoints == null || waypoints.Length == 0) return;

        if (HasArrived())
        {
            waypointWaitTimer += Time.deltaTime;
            if (waypointWaitTimer >= waypointWaitTime)
            {
                waypointWaitTimer = 0f;
                currentWaypoint = (currentWaypoint + 1) % waypoints.Length;
                GoToCurrentWaypoint();
            }
        }
    }

    void UpdateChase()
    {
        if (player == null)
        {
            EnterState(GuardState.Patrol);
            return;
        }

        if (CanSeePlayer)
        {
            // Actualiza el destino periódicamente: el A* recalcula la ruta hacia la posición actual del jugador.
            chaseRepathTimer -= Time.deltaTime;
            if (chaseRepathTimer <= 0f)
            {
                chaseRepathTimer = chaseRepathInterval;
                SetDestinationSafe(player.position);
            }
        }
        else if (Time.time - lastSeenTime > loseSightGraceTime)
        {
            // Lo ha perdido: investigar la última posición conocida.
            EnterState(GuardState.Alert);
        }
        else
        {
            // Durante el periodo de gracia sigue hacia la última posición conocida.
            SetDestinationSafe(LastKnownPlayerPosition);
        }
    }

    void UpdateAlert()
    {
        if (CanSeePlayer)
        {
            EnterState(GuardState.Chase);
            return;
        }

        if (!isLookingAround)
        {
            bool timedOut = Time.time - stateEnterTime > maxInvestigateTravelTime;
            if (HasArrived() || timedOut)
                StartLookingAround();
            return;
        }

        // Mira a izquierda y derecha con una oscilación senoidal.
        lookAroundTimer += Time.deltaTime;
        float offset = Mathf.Sin(lookAroundTimer * lookAroundFrequency * 2f * Mathf.PI) * lookAroundAngle;
        transform.rotation = Quaternion.Euler(0f, lookAroundBaseYaw + offset, 0f);

        if (lookAroundTimer >= lookAroundDuration)
            EnterState(GuardState.Patrol);
    }

    void StartLookingAround()
    {
        isLookingAround = true;
        lookAroundTimer = 0f;
        lookAroundBaseYaw = transform.eulerAngles.y;

        // Paramos el agente y tomamos el control de la rotación manualmente.
        agent.isStopped = true;
        agent.ResetPath();
        agent.updateRotation = false;
    }

    void StopLookingAround()
    {
        isLookingAround = false;
        if (agent != null) agent.updateRotation = true;
    }

    // ------------------------------------------------------------------ Navegación

    void GoToCurrentWaypoint()
    {
        if (waypoints == null || waypoints.Length == 0) return;

        Transform wp = waypoints[currentWaypoint];
        if (wp == null)
        {
            Debug.LogWarning($"[{nameof(GuardAI)}] '{name}': waypoint {currentWaypoint} es null, se salta.", this);
            currentWaypoint = (currentWaypoint + 1) % waypoints.Length;
            return;
        }
        SetDestinationSafe(wp.position);
    }

    /// <summary>Proyecta el punto sobre el NavMesh antes de pedir la ruta (evita fallos si el punto está fuera).</summary>
    bool SetDestinationSafe(Vector3 position)
    {
        if (!agent.isOnNavMesh) return false;

        if (NavMesh.SamplePosition(position, out NavMeshHit hit, 2f, agent.areaMask))
            position = hit.position;

        return agent.SetDestination(position);
    }

    bool HasArrived()
    {
        if (agent.pathPending) return false;

        // Ruta imposible: lo tratamos como "llegado" para no bloquear la FSM.
        if (agent.pathStatus == NavMeshPathStatus.PathInvalid) return true;

        return agent.remainingDistance <= agent.stoppingDistance + ArriveTolerance;
    }

    int GetNearestWaypointIndex()
    {
        if (waypoints == null || waypoints.Length == 0) return 0;

        int best = 0;
        float bestSqr = float.MaxValue;
        for (int i = 0; i < waypoints.Length; i++)
        {
            if (waypoints[i] == null) continue;
            float sqr = (waypoints[i].position - transform.position).sqrMagnitude;
            if (sqr < bestSqr)
            {
                bestSqr = sqr;
                best = i;
            }
        }
        return best;
    }

    // ------------------------------------------------------------------ Recálculo ante cambios del NavMesh

    void OnHazardChanged(DynamicHazardToggle hazard, bool active)
    {
        if (!repathOnHazardChange || !isActiveAndEnabled) return;
        if (pendingRepath != null) StopCoroutine(pendingRepath);
        pendingRepath = StartCoroutine(RepathAfterCarve());
    }

    /// <summary>
    /// El carving se aplica al NavMesh en el siguiente update de navegación. Esperamos un instante y
    /// volvemos a pedir el mismo destino: así el A* recalcula con el NavMesh nuevo. Esto es importante
    /// sobre todo al ABRIR una barrera, porque la ruta larga anterior sigue siendo "válida" y el agente
    /// no la recalcularía por sí mismo.
    /// </summary>
    IEnumerator RepathAfterCarve()
    {
        yield return new WaitForSeconds(hazardRepathDelay);
        pendingRepath = null;

        if (agent == null || !agent.isOnNavMesh || agent.isStopped || !agent.hasPath) yield break;

        Vector3 destination = agent.destination;
        agent.SetDestination(destination);
    }

    // ------------------------------------------------------------------ Visión

    bool CheckPlayerVisible()
    {
        if (player == null) return false;

        Vector3 eye = transform.position + Vector3.up * eyeHeight;
        Vector3 target = player.position + Vector3.up * playerTargetHeight;
        Vector3 toPlayer = target - eye;
        float distance = toPlayer.magnitude;

        // 1) Distancia.
        if (distance > viewDistance || distance < 0.0001f) return false;

        // 2) Ángulo (en el plano horizontal) o proximidad.
        Vector3 flat = Vector3.ProjectOnPlane(toPlayer, Vector3.up);
        bool insideCone = flat.sqrMagnitude < 0.0001f || Vector3.Angle(transform.forward, flat) <= viewAngle * 0.5f;
        bool insideProximity = distance <= proximitySenseRadius;
        if (!insideCone && !insideProximity) return false;

        // 3) Línea de visión: el primer objeto que golpea el rayo (ignorando al propio guardia) debe ser el jugador.
        int count = Physics.RaycastNonAlloc(eye, toPlayer / distance, visionHits, distance, visionMask, QueryTriggerInteraction.Ignore);

        float closest = float.MaxValue;
        Transform closestHit = null;
        for (int i = 0; i < count; i++)
        {
            Transform t = visionHits[i].transform;
            if (t == null || t.IsChildOf(transform)) continue; // ignorar colliders propios
            if (visionHits[i].distance < closest)
            {
                closest = visionHits[i].distance;
                closestHit = t;
            }
        }

        // Nada en medio (p.ej. el jugador está en una capa fuera de la máscara) -> visible.
        if (closestHit == null) return true;

        return closestHit == player || closestHit.IsChildOf(player);
    }

    void TryFindPlayer()
    {
        if (string.IsNullOrEmpty(playerTag)) return;

        try
        {
            GameObject go = GameObject.FindGameObjectWithTag(playerTag);
            if (go != null) player = go.transform;
        }
        catch (UnityException)
        {
            Debug.LogError($"[{nameof(GuardAI)}] El tag '{playerTag}' no existe en el proyecto.", this);
        }

        if (player == null)
            Debug.LogWarning($"[{nameof(GuardAI)}] '{name}' no encontró al jugador (tag '{playerTag}').", this);
    }

    /// <summary>Distancia hasta la primera pared en esa dirección (ignorando al propio guardia y al jugador).</summary>
    float GetOcclusionDistance(Vector3 origin, Vector3 direction, float maxDistance)
    {
        int count = Physics.RaycastNonAlloc(origin, direction, visionHits, maxDistance, visionMask, QueryTriggerInteraction.Ignore);

        float closest = maxDistance;
        for (int i = 0; i < count; i++)
        {
            Transform t = visionHits[i].transform;
            if (t == null || t.IsChildOf(transform)) continue;
            if (player != null && t.IsChildOf(player)) continue;
            if (visionHits[i].distance < closest) closest = visionHits[i].distance;
        }
        return closest;
    }

    // ------------------------------------------------------------------ Cono de visión (Game View)

    void CreateVisionCone()
    {
        if (!showVisionCone) return;

        var go = new GameObject("VisionCone");
        go.transform.SetParent(transform, false);

        var filter = go.AddComponent<MeshFilter>();
        coneRenderer = go.AddComponent<MeshRenderer>();
        coneRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        coneRenderer.receiveShadows = false;
        coneRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
        coneRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

        Material mat = coneMaterial;
        if (mat == null)
        {
            // Sprites/Default: unlit, transparente y con color por vértice; funciona en Built-in y URP.
            Shader shader = Shader.Find("Sprites/Default");
            if (shader != null)
            {
                runtimeConeMaterial = new Material(shader) { name = "VisionCone (runtime)" };
                mat = runtimeConeMaterial;
            }
            else
            {
                Debug.LogWarning($"[{nameof(GuardAI)}] No se encontró shader para el cono de visión. Asigna 'coneMaterial'.", this);
            }
        }
        coneRenderer.sharedMaterial = mat;

        coneMesh = new Mesh { name = "VisionCone" };
        coneMesh.MarkDynamic();
        filter.sharedMesh = coneMesh;
    }

    /// <summary>Reserva vértices/triángulos para un abanico: vértice 0 = origen, 1..n+1 = arco.</summary>
    void AllocateCone(int segments)
    {
        coneVertices = new Vector3[segments + 2];
        coneColors = new Color[segments + 2];
        var triangles = new int[segments * 3];
        for (int i = 0; i < segments; i++)
        {
            triangles[i * 3] = 0;
            triangles[i * 3 + 1] = i + 1;
            triangles[i * 3 + 2] = i + 2;
        }

        coneMesh.Clear();
        coneMesh.vertices = coneVertices;
        coneMesh.colors = coneColors;
        coneMesh.triangles = triangles;
        builtConeSegments = segments;
    }

    void UpdateVisionCone()
    {
        if (coneMesh == null || coneRenderer == null) return;

        coneRenderer.enabled = showVisionCone;
        if (!showVisionCone) return;

        if (builtConeSegments != coneSegments) AllocateCone(coneSegments);

        Color stateColor = GetStateColor(CurrentState);
        Color center = stateColor;
        center.a = CanSeePlayer ? coneAlphaSeeing : coneAlpha;
        Color edge = stateColor;
        edge.a = center.a * 0.25f; // degradado: más opaco cerca del guardia

        Vector3 eye = transform.position + Vector3.up * eyeHeight;
        Vector3 localOrigin = new Vector3(0f, coneHeightOffset, 0f);
        float half = viewAngle * 0.5f;

        coneVertices[0] = localOrigin;
        coneColors[0] = center;

        for (int i = 0; i <= coneSegments; i++)
        {
            float angle = Mathf.Lerp(-half, half, i / (float)coneSegments);
            Vector3 localDir = Quaternion.Euler(0f, angle, 0f) * Vector3.forward;

            float distance = viewDistance;
            if (coneOcclusion)
                distance = GetOcclusionDistance(eye, transform.TransformDirection(localDir), viewDistance);

            coneVertices[i + 1] = localOrigin + localDir * distance;
            coneColors[i + 1] = edge;
        }

        coneMesh.vertices = coneVertices;
        coneMesh.colors = coneColors;
        coneMesh.RecalculateBounds();
    }

    // ------------------------------------------------------------------ Feedback visual

    Color GetStateColor(GuardState state)
    {
        switch (state)
        {
            case GuardState.Alert: return alertColor;
            case GuardState.Chase: return chaseColor;
            default:               return patrolColor;
        }
    }

    void ApplyStateColor()
    {
        Color c = GetStateColor(CurrentState);

        foreach (var mat in statusMaterials)
        {
            if (mat == null) continue;

            if (mat.HasProperty(BaseColorId)) mat.SetColor(BaseColorId, c);
            if (mat.HasProperty(ColorId))     mat.SetColor(ColorId, c);

            if (useEmission && mat.HasProperty(EmissionColorId))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor(EmissionColorId, c * emissionIntensity);
            }
        }

        if (statusLight != null)
            statusLight.color = c;
    }

    // ------------------------------------------------------------------ Gizmos

    void OnDrawGizmosSelected()
    {
        Vector3 eye = transform.position + Vector3.up * eyeHeight;
        Color stateColor = Application.isPlaying ? GetStateColor(CurrentState) : patrolColor;

        // Cono de visión.
        Gizmos.color = stateColor;
        float half = viewAngle * 0.5f;
        const int segments = 24;
        Vector3 prev = eye + Quaternion.Euler(0f, -half, 0f) * transform.forward * viewDistance;
        Gizmos.DrawLine(eye, prev);
        for (int i = 1; i <= segments; i++)
        {
            float a = Mathf.Lerp(-half, half, i / (float)segments);
            Vector3 p = eye + Quaternion.Euler(0f, a, 0f) * transform.forward * viewDistance;
            Gizmos.DrawLine(prev, p);
            prev = p;
        }
        Gizmos.DrawLine(eye, prev);

        // Radio de proximidad.
        if (proximitySenseRadius > 0f)
        {
            Gizmos.color = new Color(stateColor.r, stateColor.g, stateColor.b, 0.35f);
            Gizmos.DrawWireSphere(transform.position, proximitySenseRadius);
        }

        // Ruta de patrulla.
        if (waypoints != null && waypoints.Length > 0)
        {
            Gizmos.color = Color.cyan;
            for (int i = 0; i < waypoints.Length; i++)
            {
                Transform a = waypoints[i];
                Transform b = waypoints[(i + 1) % waypoints.Length];
                if (a == null) continue;
                Gizmos.DrawWireSphere(a.position, 0.3f);
                if (b != null && waypoints.Length > 1) Gizmos.DrawLine(a.position, b.position);
            }
        }

        if (!Application.isPlaying || player == null) return;

        // Rayo de visión hacia el jugador y última posición conocida.
        Gizmos.color = CanSeePlayer ? Color.red : Color.gray;
        Gizmos.DrawLine(eye, player.position + Vector3.up * playerTargetHeight);

        if (CurrentState == GuardState.Alert)
        {
            Gizmos.color = alertColor;
            Gizmos.DrawWireSphere(LastKnownPlayerPosition, 0.5f);
        }
    }
}
