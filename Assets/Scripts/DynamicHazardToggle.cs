using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Events;

/// <summary>
/// Barrera interactiva (puerta, láser, compuerta...) que puede activarse/desactivarse en tiempo de ejecución.
///
/// Cuando está ACTIVA:
///   - Su NavMeshObstacle (con carving) "recorta" el NavMesh, de modo que el A* del NavMeshAgent
///     ya no puede trazar rutas a través de ella y debe recalcular un camino alternativo.
///   - Sus colliders bloquean físicamente al jugador y la línea de visión de los guardias.
/// Cuando está INACTIVA, el hueco del NavMesh se restaura y el camino vuelve a quedar libre.
///
/// IMPORTANTE: este script NO desactiva su propio GameObject (si lo hiciera, no se podría volver a activar
/// desde el jugador). Asigna en <see cref="visuals"/> los hijos que contienen la malla/efecto visual.
/// </summary>
[DisallowMultipleComponent]
public class DynamicHazardToggle : MonoBehaviour
{
    // ------------------------------------------------------------------ Registro global

    static readonly List<DynamicHazardToggle> registry = new List<DynamicHazardToggle>();

    /// <summary>Todas las barreras habilitadas en la escena.</summary>
    public static IReadOnlyList<DynamicHazardToggle> All => registry;

    /// <summary>Se dispara cada vez que CUALQUIER barrera cambia de estado (barrera, nuevoEstado).
    /// Los guardias lo escuchan para forzar un recálculo de ruta.</summary>
    public static event Action<DynamicHazardToggle, bool> AnyStateChanged;

    // Limpia el estado estático si "Enter Play Mode Options" tiene desactivado el Domain Reload.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        registry.Clear();
        AnyStateChanged = null;
    }

    // ------------------------------------------------------------------ Inspector

    [Header("Estado inicial")]
    [Tooltip("¿La barrera empieza bloqueando el paso?")]
    [SerializeField] bool startActive = true;

    [Header("Referencias")]
    [Tooltip("NavMeshObstacle que recorta el NavMesh. Si se deja vacío se busca en este objeto o en sus hijos.")]
    [SerializeField] NavMeshObstacle obstacle;

    [Tooltip("Objetos puramente visuales (malla del láser, puerta, partículas...). Se activan/desactivan con la barrera. " +
             "No incluyas este mismo GameObject.")]
    [SerializeField] GameObject[] visuals = Array.Empty<GameObject>();

    [Tooltip("Colliders sólidos que bloquean al jugador y la visión. Si se deja vacío se recogen automáticamente " +
             "todos los colliders NO trigger de los hijos.")]
    [SerializeField] Collider[] blockingColliders = Array.Empty<Collider>();

    [Header("Configuración del NavMeshObstacle")]
    [Tooltip("Solo recortar cuando el obstáculo esté quieto. Para puertas/láseres fijos debe ser true (más eficiente).")]
    [SerializeField] bool carveOnlyStationary = true;

    [Header("Interacción")]
    [Tooltip("Punto desde el que se mide la distancia del jugador. Si es null se usa este transform.")]
    [SerializeField] Transform interactionPoint;

    [Header("Eventos")]
    [Tooltip("Se invoca con el nuevo estado (true = bloqueando). Útil para sonidos, animaciones, UI...")]
    public UnityEvent<bool> onStateChanged = new UnityEvent<bool>();

    [Header("Debug")]
    [SerializeField] bool logChanges = true;

    // ------------------------------------------------------------------ Estado

    /// <summary>true = la barrera está bloqueando el paso.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Posición usada para calcular la distancia de interacción.</summary>
    public Vector3 InteractionPosition => interactionPoint != null ? interactionPoint.position : transform.position;

    // ------------------------------------------------------------------ Ciclo de vida

    void Reset()
    {
        // Al añadir el componente en el editor, intenta dejarlo listo para usar.
        obstacle = GetComponentInChildren<NavMeshObstacle>();
        if (obstacle == null)
        {
            obstacle = gameObject.AddComponent<NavMeshObstacle>();
            obstacle.shape = NavMeshObstacleShape.Box;
        }
        obstacle.carving = true;
    }

    void Awake()
    {
        if (obstacle == null)
            obstacle = GetComponentInChildren<NavMeshObstacle>();

        if (obstacle != null)
        {
            // Carving = true es la clave: el obstáculo modifica el NavMesh y obliga al A* a buscar otra ruta.
            obstacle.carving = true;
            obstacle.carveOnlyStationary = carveOnlyStationary;
        }
        else
        {
            Debug.LogWarning($"[{nameof(DynamicHazardToggle)}] '{name}' no tiene NavMeshObstacle: " +
                             "no bloqueará la navegación de los agentes.", this);
        }

        if (blockingColliders == null || blockingColliders.Length == 0)
            blockingColliders = CollectSolidColliders();

        if (visuals != null)
        {
            foreach (var v in visuals)
            {
                if (v == gameObject)
                    Debug.LogWarning($"[{nameof(DynamicHazardToggle)}] '{name}' tiene su propio GameObject en 'visuals'. " +
                                     "Usa un hijo para la parte visual o no podrá reactivarse.", this);
            }
        }
    }

    void OnEnable()
    {
        if (!registry.Contains(this)) registry.Add(this);
    }

    void OnDisable()
    {
        registry.Remove(this);
    }

    void Start()
    {
        // Estado inicial sin disparar eventos (no queremos que los guardias "reaccionen" al cargar la escena).
        ApplyState(startActive, notify: false);
    }

    // ------------------------------------------------------------------ API pública

    /// <summary>Alterna entre bloqueado/libre.</summary>
    public void Toggle() => SetState(!IsActive);

    /// <summary>Fija el estado de la barrera.</summary>
    public void SetState(bool active)
    {
        if (active == IsActive) return;
        ApplyState(active, notify: true);
    }

    /// <summary>Devuelve la barrera más cercana a <paramref name="position"/> dentro de <paramref name="maxDistance"/>, o null.</summary>
    public static DynamicHazardToggle FindClosest(Vector3 position, float maxDistance)
    {
        DynamicHazardToggle best = null;
        float bestSqr = maxDistance * maxDistance;

        foreach (var hazard in registry)
        {
            if (hazard == null) continue;
            float sqr = (hazard.InteractionPosition - position).sqrMagnitude;
            if (sqr <= bestSqr)
            {
                bestSqr = sqr;
                best = hazard;
            }
        }
        return best;
    }

    // ------------------------------------------------------------------ Implementación

    void ApplyState(bool active, bool notify)
    {
        IsActive = active;

        // 1) Navegación: habilitar el obstáculo recorta el NavMesh; deshabilitarlo lo restaura.
        if (obstacle != null)
            obstacle.enabled = active;

        // 2) Física / visión.
        if (blockingColliders != null)
        {
            foreach (var col in blockingColliders)
                if (col != null) col.enabled = active;
        }

        // 3) Visual.
        if (visuals != null)
        {
            foreach (var v in visuals)
                if (v != null && v != gameObject) v.SetActive(active);
        }

        if (!notify) return;

        if (logChanges)
            Debug.Log($"[{nameof(DynamicHazardToggle)}] '{name}' -> {(active ? "BLOQUEANDO (carving ON)" : "LIBRE (carving OFF)")}", this);

        onStateChanged?.Invoke(active);
        AnyStateChanged?.Invoke(this, active);
    }

    Collider[] CollectSolidColliders()
    {
        var result = new List<Collider>();
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            if (!col.isTrigger) result.Add(col);
        }
        return result.ToArray();
    }

    // ------------------------------------------------------------------ Gizmos

    void OnDrawGizmos()
    {
        var obs = obstacle != null ? obstacle : GetComponentInChildren<NavMeshObstacle>();
        bool active = Application.isPlaying ? IsActive : startActive;

        Gizmos.color = active ? new Color(1f, 0.15f, 0.15f, 0.9f) : new Color(0.2f, 1f, 0.3f, 0.6f);

        if (obs != null)
        {
            Gizmos.matrix = obs.transform.localToWorldMatrix;
            if (obs.shape == NavMeshObstacleShape.Box)
            {
                Gizmos.DrawWireCube(obs.center, obs.size);
            }
            else
            {
                Gizmos.DrawWireSphere(obs.center, obs.radius);
            }
            Gizmos.matrix = Matrix4x4.identity;
        }

        Gizmos.DrawIcon(InteractionPosition + Vector3.up * 2f, active ? "console.erroricon.sml" : "console.infoicon.sml", true);
    }
}
