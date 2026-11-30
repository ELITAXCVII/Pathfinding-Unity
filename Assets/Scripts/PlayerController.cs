using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Controlador del jugador para vista en tercera persona / isométrica.
///
/// - Movimiento WASD (o flechas) RELATIVO A LA CÁMARA: "W" siempre es "hacia arriba en pantalla",
///   lo que resulta natural en una cámara isométrica girada 45°.
/// - Usa CharacterController (colisiones sin física de Rigidbody) más una gravedad simple.
/// - Tecla 'E': activa/desactiva la <see cref="DynamicHazardToggle"/> más cercana dentro del rango,
///   lo que cambia el NavMesh (carving) y obliga a los guardias a recalcular su ruta.
///
/// INPUT: compatible con ambos sistemas según Project Settings > Player > Active Input Handling:
///   - "Input System Package" o "Both"  -> ENABLE_INPUT_SYSTEM          -> se usa Keyboard.current.
///   - "Input Manager (Old)"            -> ENABLE_LEGACY_INPUT_MANAGER  -> se usa Input.GetKey.
/// Se leen teclas concretas (no ejes) para no depender de la configuración del Input Manager.
/// Asegúrate de que el GameObject tenga el tag "Player" para que los guardias lo encuentren automáticamente.
/// </summary>
[RequireComponent(typeof(CharacterController))]
public class PlayerController : MonoBehaviour
{
    [Header("Movimiento")]
    [SerializeField, Min(0f)] float moveSpeed = 5f;
    [Tooltip("Velocidad de giro hacia la dirección de movimiento (grados/segundo).")]
    [SerializeField, Min(0f)] float rotationSpeed = 720f;
    [SerializeField] float gravity = -20f;

    [Tooltip("Cámara de referencia para el movimiento. Si es null se usa Camera.main; si tampoco existe, se usan los ejes del mundo.")]
    [SerializeField] Transform cameraTransform;

    [Header("Interacción")]
#if ENABLE_INPUT_SYSTEM
    [SerializeField] Key interactKey = Key.E;
#else
    // Nombre distinto para que Unity no reinterprete el valor serializado al cambiar de sistema de input.
    [SerializeField] KeyCode legacyInteractKey = KeyCode.E;
#endif
    [Tooltip("Distancia máxima para activar una barrera.")]
    [SerializeField, Min(0f)] float interactRange = 2.5f;

    CharacterController controller;
    float verticalVelocity;

    /// <summary>Barrera que se activaría si se pulsa la tecla ahora mismo (útil para mostrar un prompt en UI).</summary>
    public DynamicHazardToggle HazardInRange { get; private set; }

    void Awake()
    {
        controller = GetComponent<CharacterController>();

        if (cameraTransform == null && Camera.main != null)
            cameraTransform = Camera.main.transform;
    }

    void Update()
    {
        HazardInRange = DynamicHazardToggle.FindClosest(transform.position, interactRange);

        Move(ReadMoveInput());

        if (InteractPressedThisFrame())
            TryInteract();
    }

    // ------------------------------------------------------------------ Input (Input System / Input Manager)

    Vector2 ReadMoveInput()
    {
        float x = 0f, y = 0f;

#if ENABLE_INPUT_SYSTEM
        Keyboard kb = Keyboard.current;
        if (kb == null) return Vector2.zero; // sin teclado conectado
        if (kb.dKey.isPressed || kb.rightArrowKey.isPressed) x += 1f;
        if (kb.aKey.isPressed || kb.leftArrowKey.isPressed)  x -= 1f;
        if (kb.wKey.isPressed || kb.upArrowKey.isPressed)    y += 1f;
        if (kb.sKey.isPressed || kb.downArrowKey.isPressed)  y -= 1f;
#elif ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) x += 1f;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow))  x -= 1f;
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow))    y += 1f;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow))  y -= 1f;
#endif

        // Normaliza para que la diagonal no sea más rápida.
        return Vector2.ClampMagnitude(new Vector2(x, y), 1f);
    }

    bool InteractPressedThisFrame()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard kb = Keyboard.current;
        return kb != null && kb[interactKey].wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
        return Input.GetKeyDown(legacyInteractKey);
#else
        return false;
#endif
    }

    // ------------------------------------------------------------------ Movimiento

    void Move(Vector2 input)
    {
        GetCameraAxes(out Vector3 forward, out Vector3 right);
        Vector3 moveDir = forward * input.y + right * input.x;

        // Rotación suave hacia donde se mueve.
        if (moveDir.sqrMagnitude > 0.0001f)
        {
            Quaternion target = Quaternion.LookRotation(moveDir, Vector3.up);
            transform.rotation = Quaternion.RotateTowards(transform.rotation, target, rotationSpeed * Time.deltaTime);
        }

        // Gravedad: pequeña fuerza hacia abajo cuando está en el suelo para mantener isGrounded estable.
        if (controller.isGrounded && verticalVelocity < 0f)
            verticalVelocity = -2f;
        verticalVelocity += gravity * Time.deltaTime;

        Vector3 velocity = moveDir * moveSpeed + Vector3.up * verticalVelocity;
        controller.Move(velocity * Time.deltaTime);
    }

    /// <summary>Calcula los ejes adelante/derecha proyectados en el plano XZ según la cámara.</summary>
    void GetCameraAxes(out Vector3 forward, out Vector3 right)
    {
        if (cameraTransform == null)
        {
            forward = Vector3.forward;
            right = Vector3.right;
            return;
        }

        forward = Vector3.ProjectOnPlane(cameraTransform.forward, Vector3.up);

        // Cámara cenital (mirando recto hacia abajo): usar su "arriba" como adelante.
        if (forward.sqrMagnitude < 0.0001f)
            forward = Vector3.ProjectOnPlane(cameraTransform.up, Vector3.up);

        forward.Normalize();
        right = Vector3.Cross(Vector3.up, forward);
    }

    // ------------------------------------------------------------------ Interacción

    void TryInteract()
    {
        if (HazardInRange == null)
        {
            Debug.Log($"[{nameof(PlayerController)}] No hay ninguna barrera a menos de {interactRange} m.", this);
            return;
        }

        HazardInRange.Toggle();
    }

    void OnDrawGizmosSelected()
    {
        Gizmos.color = new Color(0.3f, 0.7f, 1f, 0.8f);
        Gizmos.DrawWireSphere(transform.position, interactRange);
    }
}
