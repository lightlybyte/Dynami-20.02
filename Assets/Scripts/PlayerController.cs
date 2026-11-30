
using UnityEngine;
using UnityEngine.InputSystem;

[RequireComponent(typeof(CharacterController))]
public class PlayerController : MonoBehaviour
{
    [Header("Movement Actions")]
    [SerializeField] private InputActionReference moveForward;
    [SerializeField] private InputActionReference moveBackward;
    [SerializeField] private InputActionReference moveLeft;
    [SerializeField] private InputActionReference moveRight;
    [SerializeField] private InputActionReference jumpAction;

    [Header("Camera Actions")]
    [SerializeField] private InputActionReference lookAction;

    [Header("Movement")]
    [SerializeField] private float moveSpeed = 5f;
    [SerializeField] private float jumpHeight = 1.5f;
    [SerializeField] private float gravity = -20f;
    [SerializeField] private float rotationSpeed = 12f;

    [Header("Third Person Camera")]
    [SerializeField] private Camera playerCamera;
    [SerializeField] private float cameraHeight = 1.5f;
    [SerializeField] private float cameraDistance = 4f;
    [SerializeField] private float cameraSensitivity = 0.12f;
    [SerializeField] private float minPitch = -35f;
    [SerializeField] private float maxPitch = 70f;

    [Header("Camera Responsiveness")]
    [SerializeField] private float followSmoothness = 12f;
    [SerializeField] private float rotationSmoothness = 15f;
    [SerializeField] private float cameraCollisionRadius = 0.2f;
    [SerializeField] private LayerMask cameraCollisionMask = ~0;

    [Header("Dynamic Camera")]
    [SerializeField] private float movementFOV = 5f;
    [SerializeField] private float fovSmoothness = 5f;
    [SerializeField] private float movementBobAmount = 0.035f;
    [SerializeField] private float movementBobSpeed = 9f;
    [SerializeField] private float movementTilt = 3f;
    [SerializeField] private float dynamicDistance = 0.5f;

    private CharacterController controller;

    private float verticalVelocity;
    private float yaw;
    private float pitch = 15f;
    private float bobTimer;
    private float currentTilt;

    private Vector3 cameraVelocity;
    private Vector3 currentCameraPosition;

    private float baseFOV;
    private float currentFOV;

    private Vector3 horizontalVelocity;

    private void Awake()
    {
        controller = GetComponent<CharacterController>();

        if (playerCamera == null)
            playerCamera = Camera.main;

        if (playerCamera != null)
        {
            baseFOV = playerCamera.fieldOfView;
            currentFOV = baseFOV;
        }

        yaw = transform.eulerAngles.y;
    }

    private void OnEnable()
    {
        EnableActions();
    }

    private void OnDisable()
    {
        DisableActions();
    }

    private void EnableActions()
    {
        moveForward.action.Enable();
        moveBackward.action.Enable();
        moveLeft.action.Enable();
        moveRight.action.Enable();
        jumpAction.action.Enable();
        lookAction.action.Enable();
    }

    private void DisableActions()
    {
        moveForward.action.Disable();
        moveBackward.action.Disable();
        moveLeft.action.Disable();
        moveRight.action.Disable();
        jumpAction.action.Disable();
        lookAction.action.Disable();
    }

    private void Start()
    {
        if (playerCamera == null)
        {
            Debug.LogError("PlayerController: No camera assigned!");
            enabled = false;
            return;
        }

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;

        Vector3 angles = playerCamera.transform.eulerAngles;

        yaw = angles.y;
    }

    private void Update()
    {
        HandleLook();
        HandleMovement();
    }

    private void LateUpdate()
    {
        HandleCamera();
    }

    private void HandleLook()
    {
        Vector2 look = lookAction.action.ReadValue<Vector2>();

        yaw += look.x * cameraSensitivity;
        pitch -= look.y * cameraSensitivity;

        pitch = Mathf.Clamp(pitch, minPitch, maxPitch);
    }

    private void HandleMovement()
    {
        float x =
            (moveRight.action.IsPressed() ? 1f : 0f) -
            (moveLeft.action.IsPressed() ? 1f : 0f);

        float z =
            (moveForward.action.IsPressed() ? 1f : 0f) -
            (moveBackward.action.IsPressed() ? 1f : 0f);

        Vector3 input = Vector3.ClampMagnitude(
            new Vector3(x, 0f, z), 1f
        );

        Quaternion cameraRotation = Quaternion.Euler(0f, yaw, 0f);

        Vector3 direction = cameraRotation * input;

        horizontalVelocity = direction * moveSpeed;

        if (direction.sqrMagnitude > 0.01f)
        {
            Quaternion targetRotation =
                Quaternion.LookRotation(direction);

            transform.rotation = Quaternion.Slerp(
                transform.rotation,
                targetRotation,
                rotationSpeed * Time.deltaTime
            );
        }

        if (controller.isGrounded)
        {
            if (verticalVelocity < 0f)
                verticalVelocity = -2f;

            if (jumpAction.action.WasPressedThisFrame())
            {
                verticalVelocity =
                    Mathf.Sqrt(jumpHeight * -2f * gravity);
            }
        }

        verticalVelocity += gravity * Time.deltaTime;

        Vector3 movement =
            horizontalVelocity +
            Vector3.up * verticalVelocity;

        controller.Move(movement * Time.deltaTime);
    }

    private void HandleCamera()
    {
        float dt = Time.deltaTime;

        Vector3 target = transform.position +
                         Vector3.up * cameraHeight;

        float speed = horizontalVelocity.magnitude;

        // Camera dynamically moves further back during movement.
        float distance = cameraDistance +
                         Mathf.Clamp01(speed / moveSpeed) *
                         dynamicDistance;

        Quaternion orbitRotation =
            Quaternion.Euler(pitch, yaw, 0f);

        Vector3 cameraDirection =
            orbitRotation * Vector3.back;

        Vector3 desiredPosition =
            target + cameraDirection * distance;

        // Prevent camera from clipping through obstacles.
        Vector3 rayDirection =
            (desiredPosition - target).normalized;

        float rayDistance = Vector3.Distance(
            target, desiredPosition
        );

        if (Physics.SphereCast(
            target,
            cameraCollisionRadius,
            rayDirection,
            out RaycastHit hit,
            rayDistance,
            cameraCollisionMask,
            QueryTriggerInteraction.Ignore))
        {
            desiredPosition = target +
                rayDirection *
                Mathf.Max(0.1f, hit.distance - 0.05f);
        }

        // Procedural movement bob.
        bool moving = speed > 0.1f && controller.isGrounded;

        if (moving)
            bobTimer += dt * movementBobSpeed;
        else
            bobTimer = Mathf.Lerp(bobTimer, 0f, dt * 5f);

        float bob = moving
            ? Mathf.Sin(bobTimer) * movementBobAmount
            : 0f;

        desiredPosition += Vector3.up * bob;

        // Smooth position following.
        if (currentCameraPosition == Vector3.zero)
            currentCameraPosition = desiredPosition;

        currentCameraPosition = Vector3.SmoothDamp(
            currentCameraPosition,
            desiredPosition,
            ref cameraVelocity,
            1f / Mathf.Max(0.01f, followSmoothness)
        );

        playerCamera.transform.position =
            currentCameraPosition;

        // Camera tilt based on sideways movement.
        float sideways = Vector3.Dot(
            horizontalVelocity,
            transform.right
        );

        float targetTilt = -sideways / Mathf.Max(0.01f, moveSpeed)
                           * movementTilt;

        currentTilt = Mathf.Lerp(
            currentTilt,
            targetTilt,
            dt * rotationSmoothness
        );

        Quaternion targetCameraRotation =
            orbitRotation *
            Quaternion.Euler(0f, 0f, currentTilt);

        playerCamera.transform.rotation =
            Quaternion.Slerp(
                playerCamera.transform.rotation,
                targetCameraRotation,
                dt * rotationSmoothness
            );

        // Dynamic FOV.
        float targetFOV = baseFOV +
            Mathf.Clamp01(speed / moveSpeed) * movementFOV;

        currentFOV = Mathf.Lerp(
            currentFOV,
            targetFOV,
            dt * fovSmoothness
        );

        playerCamera.fieldOfView = currentFOV;
    }
}
