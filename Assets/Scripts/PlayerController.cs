
using UnityEngine;
using UnityEngine.InputSystem;

[DisallowMultipleComponent]
[RequireComponent(typeof(CharacterController))]
public sealed class PlayerController : MonoBehaviour
{
    #region Input

    [Header("Movement Actions")]
    [SerializeField] private InputActionReference moveForward;
    [SerializeField] private InputActionReference moveBackward;
    [SerializeField] private InputActionReference moveLeft;
    [SerializeField] private InputActionReference moveRight;
    [SerializeField] private InputActionReference jumpAction;

    [Header("Camera Actions")]
    [SerializeField] private InputActionReference lookAction;

    private InputAction forwardInput;
    private InputAction backwardInput;
    private InputAction leftInput;
    private InputAction rightInput;
    private InputAction jumpInput;
    private InputAction lookInput;

    #endregion

    #region Movement

    [Header("Movement")]
    [SerializeField, Min(0f)] private float moveSpeed = 5f;
    [SerializeField, Min(0f)] private float jumpHeight = 1.5f;
    [SerializeField] private float gravity = -20f;
    [SerializeField, Min(0f)] private float rotationSpeed = 12f;

    private CharacterController controller;

    private float verticalVelocity;
    private float yaw;
    private float pitch = 15f;

    private Vector3 horizontalVelocity;

    #endregion

    #region Camera

    [Header("Third Person Camera")]
    [SerializeField] private Camera playerCamera;

    [SerializeField] private float cameraHeight = 1.5f;
    [SerializeField, Min(0.1f)] private float cameraDistance = 4f;
    [SerializeField] private float cameraSensitivity = 0.12f;
    [SerializeField] private float minPitch = -35f;
    [SerializeField] private float maxPitch = 70f;

    [Header("Camera Responsiveness")]
    [SerializeField, Min(0.01f)] private float followSmoothness = 12f;
    [SerializeField, Min(0.01f)] private float rotationSmoothness = 15f;
    [SerializeField, Min(0f)] private float cameraCollisionRadius = 0.2f;
    [SerializeField] private LayerMask cameraCollisionMask = ~0;

    [Header("Dynamic Camera")]
    [SerializeField] private float movementFOV = 5f;
    [SerializeField, Min(0.01f)] private float fovSmoothness = 5f;
    [SerializeField] private float movementBobAmount = 0.035f;
    [SerializeField] private float movementBobSpeed = 9f;
    [SerializeField] private float movementTilt = 3f;
    [SerializeField] private float dynamicDistance = 0.5f;

    private Vector3 cameraVelocity;
    private Vector3 currentCameraPosition;

    private float bobTimer;
    private float currentTilt;
    private float baseFOV;
    private float currentFOV;

    private bool cameraInitialized;

    private const float MovementThreshold = 0.01f;

    #endregion

    #region Unity Lifecycle

    private void Awake()
    {
        controller = GetComponent<CharacterController>();

        CacheInputs();

        if (playerCamera == null)
            playerCamera = Camera.main;

        if (playerCamera != null)
        {
            baseFOV = playerCamera.fieldOfView;
            currentFOV = baseFOV;

            yaw = playerCamera.transform.eulerAngles.y;
        }
        else
        {
            yaw = transform.eulerAngles.y;
        }
    }

    private void OnEnable()
    {
        SetInputEnabled(true);
    }

    private void OnDisable()
    {
        SetInputEnabled(false);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    private void Start()
    {
        if (playerCamera == null)
        {
            Debug.LogError(
                "PlayerController: No camera assigned!", this
            );

            enabled = false;
            return;
        }

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    private void Update()
    {
        float dt = Time.deltaTime;

        HandleLook();
        HandleMovement(dt);
    }

    private void LateUpdate()
    {
        if (playerCamera == null)
            return;

        HandleCamera(Time.deltaTime);
    }

    #endregion

    #region Input Management

    private void CacheInputs()
    {
        forwardInput = moveForward != null ? moveForward.action : null;
        backwardInput = moveBackward != null ? moveBackward.action : null;
        leftInput = moveLeft != null ? moveLeft.action : null;
        rightInput = moveRight != null ? moveRight.action : null;
        jumpInput = jumpAction != null ? jumpAction.action : null;
        lookInput = lookAction != null ? lookAction.action : null;
    }

    private void SetInputEnabled(bool state)
    {
        SetAction(forwardInput, state);
        SetAction(backwardInput, state);
        SetAction(leftInput, state);
        SetAction(rightInput, state);
        SetAction(jumpInput, state);
        SetAction(lookInput, state);
    }

    private static void SetAction(InputAction action, bool state)
    {
        if (action == null)
            return;

        if (state)
        {
            if (!action.enabled)
                action.Enable();
        }
        else
        {
            if (action.enabled)
                action.Disable();
        }
    }

    #endregion

    #region Movement

    private void HandleLook()
    {
        if (lookInput == null)
            return;

        Vector2 look = lookInput.ReadValue<Vector2>();

        yaw += look.x * cameraSensitivity;
        pitch = Mathf.Clamp(
            pitch - look.y * cameraSensitivity,
            minPitch,
            maxPitch
        );
    }

    private void HandleMovement(float dt)
    {
        float x =
            (rightInput != null && rightInput.IsPressed() ? 1f : 0f) -
            (leftInput != null && leftInput.IsPressed() ? 1f : 0f);

        float z =
            (forwardInput != null && forwardInput.IsPressed() ? 1f : 0f) -
            (backwardInput != null && backwardInput.IsPressed() ? 1f : 0f);

        Vector3 input = new Vector3(x, 0f, z);

        float inputMagnitude = input.sqrMagnitude;

        if (inputMagnitude > 1f)
            input *= 1f / Mathf.Sqrt(inputMagnitude);

        Quaternion yawRotation = Quaternion.Euler(0f, yaw, 0f);

        Vector3 direction = yawRotation * input;

        horizontalVelocity = direction * moveSpeed;

        if (inputMagnitude > MovementThreshold)
        {
            Quaternion targetRotation =
                Quaternion.LookRotation(direction);

            float rotationFactor =
                1f - Mathf.Exp(-rotationSpeed * dt);

            transform.rotation = Quaternion.Slerp(
                transform.rotation,
                targetRotation,
                rotationFactor
            );
        }

        if (controller.isGrounded)
        {
            if (verticalVelocity < 0f)
                verticalVelocity = -2f;

            if (jumpInput != null &&
                jumpInput.WasPressedThisFrame())
            {
                verticalVelocity = Mathf.Sqrt(
                    jumpHeight * -2f * gravity
                );
            }
        }

        verticalVelocity += gravity * dt;

        Vector3 movement = horizontalVelocity;
        movement.y = verticalVelocity;

        controller.Move(movement * dt);
    }

    #endregion

    #region Camera

    private void HandleCamera(float dt)
    {
        Vector3 target = transform.position;
        target.y += cameraHeight;

        float speed = horizontalVelocity.magnitude;

        float speedFactor = moveSpeed > 0f
            ? Mathf.Clamp01(speed / moveSpeed)
            : 0f;

        float distance = cameraDistance +
                         speedFactor * dynamicDistance;

        Quaternion orbitRotation =
            Quaternion.Euler(pitch, yaw, 0f);

        Vector3 cameraDirection =
            orbitRotation * Vector3.back;

        Vector3 desiredPosition =
            target + cameraDirection * distance;

        // Camera collision.
        if (cameraCollisionRadius > 0f &&
            Physics.SphereCast(
                target,
                cameraCollisionRadius,
                cameraDirection,
                out RaycastHit hit,
                distance,
                cameraCollisionMask,
                QueryTriggerInteraction.Ignore))
        {
            desiredPosition = target +
                cameraDirection *
                Mathf.Max(0.1f, hit.distance - 0.05f);
        }

        // Procedural movement bob.
        bool moving = speed > 0.1f && controller.isGrounded;

        if (moving)
        {
            bobTimer += dt * movementBobSpeed;
        }
        else
        {
            bobTimer = Mathf.Lerp(
                bobTimer,
                0f,
                1f - Mathf.Exp(-5f * dt)
            );
        }

        if (moving)
        {
            desiredPosition.y +=
                Mathf.Sin(bobTimer) * movementBobAmount;
        }

        // Camera position smoothing.
        if (!cameraInitialized)
        {
            currentCameraPosition = desiredPosition;
            cameraInitialized = true;
        }

        float followFactor =
            1f - Mathf.Exp(-followSmoothness * dt);

        currentCameraPosition = Vector3.Lerp(
            currentCameraPosition,
            desiredPosition,
            followFactor
        );

        playerCamera.transform.position =
            currentCameraPosition;

        // Camera tilt.
        float sideways = Vector3.Dot(
            horizontalVelocity,
            transform.right
        );

        float targetTilt =
            -sideways / Mathf.Max(0.01f, moveSpeed) *
            movementTilt;

        float rotationFactor =
            1f - Mathf.Exp(-rotationSmoothness * dt);

        currentTilt = Mathf.Lerp(
            currentTilt,
            targetTilt,
            rotationFactor
        );

        Quaternion targetRotation =
            orbitRotation *
            Quaternion.Euler(0f, 0f, currentTilt);

        playerCamera.transform.rotation =
            Quaternion.Slerp(
                playerCamera.transform.rotation,
                targetRotation,
                rotationFactor
            );

        // Dynamic FOV.
        float targetFOV =
            baseFOV + speedFactor * movementFOV;

        currentFOV = Mathf.Lerp(
            currentFOV,
            targetFOV,
            1f - Mathf.Exp(-fovSmoothness * dt)
        );

        playerCamera.fieldOfView = currentFOV;
    }

    #endregion
}
