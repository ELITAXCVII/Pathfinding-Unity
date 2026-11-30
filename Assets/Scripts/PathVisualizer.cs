using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// Dibuja en tiempo real la ruta que el NavMeshAgent ha calculado con A* sobre el NavMesh
/// (<c>agent.path.corners</c>), tanto en el juego (LineRenderer, visible en el vídeo/Game View)
/// como en la Scene View (Gizmos).
///
/// - El color indica el estado de la ruta: completa / parcial (destino inalcanzable) / inválida.
/// - Detecta cuándo la ruta cambia de forma (p. ej. al cerrar/abrir una barrera con carving o al
///   cambiar costes de área) y lo resalta con un destello y un mensaje en consola.
///
/// Para demostrar costes de terreno: crea áreas en Window > AI > Navigation (Areas) con coste distinto,
/// píntalas con NavMeshModifier / NavMeshModifierVolume, rehaz el Bake y observa cómo la ruta las evita.
/// </summary>
[RequireComponent(typeof(NavMeshAgent))]
[RequireComponent(typeof(LineRenderer))]
public class PathVisualizer : MonoBehaviour
{
    [Header("LineRenderer")]
    [SerializeField, Min(0.001f)] float lineWidth = 0.12f;
    [Tooltip("Altura sobre el suelo para que la línea no se hunda en el NavMesh.")]
    [SerializeField] float heightOffset = 0.15f;
    [Tooltip("Material de la línea. Si es null se crea uno con 'Sprites/Default' (admite colores por vértice).")]
    [SerializeField] Material lineMaterial;
    [SerializeField] Color completeColor = new Color(0.1f, 0.85f, 1f);
    [SerializeField] Color partialColor = new Color(1f, 0.6f, 0.1f);
    [SerializeField] Color invalidColor = Color.red;
    [SerializeField] bool hideWhenNoPath = true;

    [Header("Actualización")]
    [Tooltip("Segundos entre actualizaciones de la línea. 0 = cada frame.")]
    [SerializeField, Min(0f)] float updateInterval = 0f;

    [Header("Detección de recálculo")]
    [SerializeField] bool logRecalculations = true;
    [Tooltip("Distancia mínima (m) para considerar que una esquina de la ruta es nueva.")]
    [SerializeField, Min(0.01f)] float cornerChangeThreshold = 0.5f;
    [SerializeField] Color recalculationFlashColor = Color.white;
    [SerializeField, Min(0f)] float flashDuration = 0.4f;

    [Header("Gizmos (Scene View)")]
    [SerializeField] bool drawGizmos = true;
    [SerializeField, Min(0f)] float cornerGizmoRadius = 0.15f;

    // ------------------------------------------------------------------ Estado público

    /// <summary>Número de veces que la forma de la ruta ha cambiado.</summary>
    public int RecalculationCount { get; private set; }
    /// <summary>Longitud total de la ruta actual (m).</summary>
    public float CurrentPathLength { get; private set; }
    public NavMeshPathStatus CurrentStatus { get; private set; } = NavMeshPathStatus.PathInvalid;

    // ------------------------------------------------------------------ Privados

    const int MaxCorners = 256;

    NavMeshAgent agent;
    LineRenderer line;
    Material runtimeMaterial;

    readonly Vector3[] corners = new Vector3[MaxCorners];
    readonly Vector3[] previousCorners = new Vector3[MaxCorners];
    readonly Vector3[] linePositions = new Vector3[MaxCorners];
    int cornerCount;
    int previousCornerCount;

    float updateTimer;
    float flashTimer;

    // ------------------------------------------------------------------ Ciclo de vida

    void Awake()
    {
        agent = GetComponent<NavMeshAgent>();
        line = GetComponent<LineRenderer>();
        SetupLineRenderer();
    }

    void OnDestroy()
    {
        if (runtimeMaterial != null) Destroy(runtimeMaterial);
    }

    void LateUpdate()
    {
        if (agent == null || line == null) return;

        if (flashTimer > 0f) flashTimer -= Time.deltaTime;

        updateTimer -= Time.deltaTime;
        if (updateTimer > 0f)
        {
            UpdateLineColor(); // el destello sigue animándose aunque no se relea la ruta
            return;
        }
        updateTimer = updateInterval;

        ReadPath();
        DetectRecalculation();
        UpdateLine();
    }

    void SetupLineRenderer()
    {
        line.useWorldSpace = true;
        line.startWidth = lineWidth;
        line.endWidth = lineWidth;
        line.numCornerVertices = 4;
        line.numCapVertices = 4;
        line.alignment = LineAlignment.View;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.positionCount = 0;

        if (lineMaterial != null)
        {
            line.sharedMaterial = lineMaterial;
        }
        else if (line.sharedMaterial == null)
        {
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");

            if (shader != null)
            {
                runtimeMaterial = new Material(shader) { name = "PathVisualizer (runtime)" };
                line.sharedMaterial = runtimeMaterial;
            }
            else
            {
                Debug.LogWarning($"[{nameof(PathVisualizer)}] No se encontró shader para la línea. Asigna 'lineMaterial'.", this);
            }
        }
    }

    // ------------------------------------------------------------------ Lectura de la ruta

    void ReadPath()
    {
        previousCornerCount = cornerCount;
        System.Array.Copy(corners, previousCorners, cornerCount);

        if (!agent.isOnNavMesh || !agent.hasPath)
        {
            cornerCount = 0;
            CurrentPathLength = 0f;
            CurrentStatus = agent.isOnNavMesh ? agent.pathStatus : NavMeshPathStatus.PathInvalid;
            return;
        }

        // agent.path devuelve una copia del NavMeshPath que el A* ha calculado.
        NavMeshPath path = agent.path;
        CurrentStatus = path.status;
        cornerCount = path.GetCornersNonAlloc(corners);

        float length = 0f;
        for (int i = 1; i < cornerCount; i++)
            length += Vector3.Distance(corners[i - 1], corners[i]);
        CurrentPathLength = length;
    }

    /// <summary>
    /// Mientras el agente avanza, las esquinas ya alcanzadas desaparecen, pero nunca aparecen esquinas nuevas.
    /// Si aparece una esquina intermedia que antes no existía, la ruta se ha recalculado con otra forma.
    /// (Se ignoran la primera esquina = posición del agente y la última = destino, que cambia al perseguir.)
    /// </summary>
    void DetectRecalculation()
    {
        if (cornerCount < 3 && previousCornerCount < 3) return;

        bool changed = false;
        float thresholdSqr = cornerChangeThreshold * cornerChangeThreshold;

        for (int i = 1; i < cornerCount - 1 && !changed; i++)
        {
            bool found = false;
            for (int j = 1; j < previousCornerCount; j++)
            {
                if ((corners[i] - previousCorners[j]).sqrMagnitude <= thresholdSqr)
                {
                    found = true;
                    break;
                }
            }
            if (!found) changed = true;
        }

        if (!changed || previousCornerCount == 0) return;

        RecalculationCount++;
        flashTimer = flashDuration;

        if (logRecalculations)
            Debug.Log($"[{nameof(PathVisualizer)}] '{name}' ruta recalculada #{RecalculationCount}: " +
                      $"{cornerCount} esquinas, {CurrentPathLength:0.0} m, estado {CurrentStatus}", this);
    }

    // ------------------------------------------------------------------ Dibujo (juego)

    void UpdateLine()
    {
        if (cornerCount < 2)
        {
            line.positionCount = 0;
            line.enabled = !hideWhenNoPath;
            return;
        }

        line.enabled = true;
        Vector3 offset = Vector3.up * heightOffset;
        for (int i = 0; i < cornerCount; i++)
            linePositions[i] = corners[i] + offset;

        line.positionCount = cornerCount;
        line.SetPositions(linePositions);
        UpdateLineColor();
    }

    void UpdateLineColor()
    {
        Color baseColor = GetStatusColor(CurrentStatus);
        Color c = flashTimer > 0f && flashDuration > 0f
            ? Color.Lerp(baseColor, recalculationFlashColor, flashTimer / flashDuration)
            : baseColor;

        line.startColor = c;
        line.endColor = c;
    }

    Color GetStatusColor(NavMeshPathStatus status)
    {
        switch (status)
        {
            case NavMeshPathStatus.PathComplete: return completeColor;
            case NavMeshPathStatus.PathPartial:  return partialColor;
            default:                              return invalidColor;
        }
    }

    // ------------------------------------------------------------------ Dibujo (Scene View)

    void OnDrawGizmos()
    {
        if (!drawGizmos || !Application.isPlaying || agent == null || cornerCount < 2) return;

        Vector3 offset = Vector3.up * heightOffset;
        Gizmos.color = GetStatusColor(CurrentStatus);

        for (int i = 0; i < cornerCount; i++)
        {
            Vector3 p = corners[i] + offset;
            if (i > 0) Gizmos.DrawLine(corners[i - 1] + offset, p);

            // Esquinas intermedias = los "giros" que ha decidido el A* (string pulling sobre los polígonos).
            if (i > 0 && i < cornerCount - 1) Gizmos.DrawSphere(p, cornerGizmoRadius);
        }

        // Destino.
        Gizmos.DrawWireSphere(corners[cornerCount - 1] + offset, cornerGizmoRadius * 3f);

#if UNITY_EDITOR
        UnityEditor.Handles.color = Gizmos.color;
        UnityEditor.Handles.Label(transform.position + Vector3.up * 2.5f,
            $"{CurrentStatus}\n{CurrentPathLength:0.0} m · {cornerCount} esquinas\nrecálculos: {RecalculationCount}");
#endif
    }
}
