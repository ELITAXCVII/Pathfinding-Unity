using UnityEngine;

/// <summary>
/// Cámara que sigue a un objetivo desde arriba con un ángulo isométrico fijo (pitch + yaw),
/// con suavizado opcional. Pensada para usarse junto a <see cref="PlayerController"/>,
/// que mueve al jugador relativo a la orientación de esta cámara.
/// </summary>
public class IsometricCameraFollow : MonoBehaviour
{
    [SerializeField] Transform target;

    [Header("Ángulo isométrico")]
    [Tooltip("Inclinación hacia abajo (grados).")]
    [SerializeField, Range(10f, 89f)] float pitch = 50f;
    [Tooltip("Rotación alrededor del eje vertical (grados). 45 = vista isométrica clásica.")]
    [SerializeField] float yaw = 45f;
    [SerializeField, Min(1f)] float distance = 24f;
    [Tooltip("Punto del objetivo al que mira la cámara (relativo a su pivote).")]
    [SerializeField] Vector3 targetOffset = new Vector3(0f, 1f, 0f);

    [Header("Suavizado")]
    [Tooltip("0 = sin suavizado.")]
    [SerializeField, Min(0f)] float smoothTime = 0.15f;

    Vector3 velocity;

    public Transform Target
    {
        get => target;
        set => target = value;
    }

    Quaternion Rotation => Quaternion.Euler(pitch, yaw, 0f);

    void LateUpdate()
    {
        if (target == null) return;

        Vector3 desired = ComputePosition();
        transform.position = smoothTime > 0f
            ? Vector3.SmoothDamp(transform.position, desired, ref velocity, smoothTime)
            : desired;
        transform.rotation = Rotation;
    }

    /// <summary>Coloca la cámara instantáneamente en su posición final (útil al cargar la escena o desde el editor).</summary>
    public void SnapToTarget()
    {
        if (target == null) return;
        transform.SetPositionAndRotation(ComputePosition(), Rotation);
        velocity = Vector3.zero;
    }

    Vector3 ComputePosition() => target.position + targetOffset - Rotation * Vector3.forward * distance;

    void Start() => SnapToTarget();
}
