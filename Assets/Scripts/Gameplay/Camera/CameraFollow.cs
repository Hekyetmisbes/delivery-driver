using UnityEngine;
using DeliveryDriver.Vehicle;
using Unity.Cinemachine;

/// <summary>
/// Araç takip kamerası (Dedicated 3rd-person Vehicle Chase Camera).
/// Cinemachine gecikmeleri ve açı bozulmalarını önlemek için LateUpdate içinde
/// doğrudan transform kontrolü yapar.
/// 
/// Güvenlik Önlemleri:
/// 1. Geri giderken kamera açısı (yaw) kilitlenir; araç arkasında kalır ve dönmez ("geri giderken hareket etmesin kamera").
/// 2. Geri giderken mesafeyi anında korur; araç kameranın içine/tavanına giremez.
/// 3. Yatay min mesafe (5.2m) ve min yükseklik (2.0m) sert sınırlarla (clamp) korunur.
/// 4. Pitch açısı (3° - 24°) sınırlandırılarak kameranın tavana dik bakması kesinlikle engellenir.
/// 5. CinemachineBrain ve CinemachineCamera runtime'da devre dışı bırakılır.
/// </summary>
public class CameraFollow : MonoBehaviour
{
    [Header("--- HEDEF AYARLARI ---")]
    [Tooltip("Takip edilecek araç")]
    public Transform target;

    [Header("--- KONUM VE MESAFE ---")]
    [Tooltip("Kameranın araca göre varsayılan konumu (X=0, Y=yükseklik, Z=negatif mesafe)")]
    [SerializeField] private Vector3 offset = new Vector3(0f, 2.1f, -4.8f);
    [Tooltip("Kameranın odaklanacağı hedef yükseklik (aracın merkezinden yukarı)")]
    [SerializeField] private float lookAtHeight = 1.05f;
    [Tooltip("Kameranın araca yatayda yaklaşabileceği MUTLAK minimum mesafe (tavana yapışmayı önler)")]
    [SerializeField] private float minHorizontalDistance = 3.6f;
    [Tooltip("Kameranın araçtan yüksekliğinin MUTLAK minimum sınırı")]
    [SerializeField] private float minHeightAboveTarget = 1.3f;

    [Header("--- AÇI VE PITCH SINIRLARI ---")]
    [Tooltip("Minimum aşağı eğim açısı (derece).")]
    [SerializeField] private float minPitchAngle = 3f;
    [Tooltip("Maksimum aşağı eğim açısı (derece). Kameranın tavana dik bakmasını önlemek için sınırlıdır.")]
    [SerializeField] private float maxPitchAngle = 24f;

    [Header("--- TAKİP YUMUŞAKLIĞI ---")]
    [Tooltip("Kamera yatay dönüş (yaw) yumuşaklık süresi")]
    [SerializeField] private float yawSmoothTime = 0.16f;
    [Tooltip("Kamera pozisyon takip yumuşaklığı")]
    [SerializeField] private float translateSmoothTime = 0.14f;
    [Tooltip("Yüksek hızda pozisyon takip yumuşaklığı")]
    [SerializeField] private float minTranslateSmoothTime = 0.06f;

    [Header("--- DİNAMİK HIZ MESAFESİ ---")]
    [Tooltip("Yüksek hızda kameranın hafifçe geriye çekilme miktarı (m)")]
    [SerializeField] private float forwardZoomOutExtra = 0.8f;
    [Tooltip("Maksimum geri çekilmenin sağlandığı hız (km/h)")]
    [SerializeField] private float forwardZoomOutSpeedKmh = 140f;

    [Header("--- DİNAMİK FOV ---")]
    [Tooltip("Araç hızına göre FOV değişimi")]
    [SerializeField] private bool enableSpeedFov = true;
    [SerializeField] private float baseFov = 60f;
    [SerializeField] private float maxSpeedFov = 68f;
    [SerializeField] private float fovMaxSpeedKmh = 150f;
    [SerializeField] private float fovLerpSpeed = 4f;

    [Header("--- GERİ GÖRÜŞ KAMERASI (HUD) ---")]
    [SerializeField] private bool enableReverseCamera = true;
    [SerializeField] private Vector3 reverseCamOffset = new Vector3(0f, 0.8f, -1.4f);
    [SerializeField] private Vector3 reverseCamEuler = new Vector3(8f, 180f, 0f);
    [SerializeField] private float reverseCamFov = 72f;
    [SerializeField] private float reverseCamVpX = 0.32f;
    [SerializeField] private float reverseCamVpY = 0.79f;
    [SerializeField] private float reverseCamVpW = 0.36f;
    [SerializeField] private float reverseCamVpH = 0.18f;
    [SerializeField] private float reverseCamStationaryThreshold = 1.0f;

    [Header("--- GERİ GÖRÜŞ KAMERASI STİLİ ---")]
    [SerializeField] private Color reverseCamBorderColor = new Color(0.1f, 0.9f, 1f, 0.85f);
    [SerializeField] private float reverseCamBorderWidth = 2.5f;
    [SerializeField] private float reverseCamFramePadding = 6f;
    [SerializeField] private float reverseCamFadeSpeed = 6f;
    [SerializeField] private float reverseCamGradientHeight = 28f;

    // Runtime state
    public static bool IsCinematicOverridden { get; set; }
    private Camera mainCamera;
    private Rigidbody targetRb;
    private float currentYaw;
    private float yawVelocity;
    private float currentFollowDistance;
    private float followDistanceVelocity;
    private Vector3 positionVelocity;
    private bool isReversing;
    private const float MaxFollowDistanceChangePerSecond = 1.2f;
    private float currentFov;
    private CameraFollowExternalControllerCoordinator externalControllerCoordinator;
    private bool isInitialized;

    // Isolate the district chase camera from the old world-space spring.
    // Keep the ordinary gameplay camera unchanged until verified locally.
    private bool districtOrbit;
    private float districtAnchorY, districtAnchorVelocity;
    private float districtOrbitSpeed, districtOrbitSpeedVelocity;
    private float districtMinGap, districtMaxGap, districtMaxGapChange;
    private float districtPreviousGap;
    private int districtCameraFrames;
    private double districtCameraTotalMs, districtCameraMaxMs;

    public void EnableDistrictOrbit()
    {
        districtOrbit = true;
        districtCameraFrames = 0;
        districtCameraTotalMs = districtCameraMaxMs = 0d;
        districtMinGap = float.PositiveInfinity;
        districtMaxGap = districtMaxGapChange = districtPreviousGap = 0f;
        if (target != null) WarpToTarget();
    }

    public string DistrictCameraSummary()
    {
        return "camera orbit frames " + districtCameraFrames +
            ", horizontal root gap min/max " + (districtCameraFrames > 0 ? districtMinGap : 0f).ToString("F3") +
            "/" + districtMaxGap.ToString("F3") + "m, max one-frame gap change " +
            districtMaxGapChange.ToString("F3") + "m, camera LateUpdate avg/max " +
            (districtCameraFrames > 0 ? districtCameraTotalMs / districtCameraFrames : 0d).ToString("F3") +
            "/" + districtCameraMaxMs.ToString("F3") + "ms";
    }

    private void Awake()
    {
        InitializeCamera();
    }

    private void Start()
    {
        if (target != null)
        {
            SetTarget(target);
        }
        else
        {
            TryResolveTarget();
        }

        WarpToTarget();
    }

    private void InitializeCamera()
    {
        if (isInitialized) return;

        mainCamera = GetComponent<Camera>();
        if (mainCamera == null)
        {
            mainCamera = Camera.main;
        }

        currentFov = baseFov;
        if (mainCamera != null)
        {
            mainCamera.fieldOfView = baseFov;
        }

        // Eski aşırı uzak mesafeleri dinamik olarak yeni sinematik kadraja güncelle
        if (offset.y >= 3.2f && offset.z <= -6.8f)
        {
            offset = new Vector3(0f, 2.1f, -4.8f);
            lookAtHeight = 1.05f;
            minHorizontalDistance = 3.6f;
            minHeightAboveTarget = 1.3f;
        }

        // Cinemachine çakışmalarını devre dışı bırak:
        // Kamera kontrolü doğrudan bu scriptin LateUpdate metodunda gerçekleşir.
        var brain = GetComponent<CinemachineBrain>();
        if (brain != null)
        {
            brain.WorldUpOverride = null;
            brain.enabled = false;
        }

        var cmCameras = FindObjectsByType<CinemachineCamera>(FindObjectsSortMode.None);
        for (int i = 0; i < cmCameras.Length; i++)
        {
            if (cmCameras[i] != null)
            {
                cmCameras[i].enabled = false;
            }
        }

        externalControllerCoordinator = new CameraFollowExternalControllerCoordinator();
        EnsureExternalControllers();

        isInitialized = true;
    }

    public void SetTarget(Transform newTarget)
    {
        InitializeCamera();

        VehicleCameraBinding binding = VehicleCameraTargetResolver.Resolve(newTarget);
        target = binding.Target;
        targetRb = binding.Rigidbody;

        if (targetRb != null)
        {
            targetRb.interpolation = RigidbodyInterpolation.Interpolate;
        }

        if (target != null)
        {
            currentYaw = target.eulerAngles.y;
            yawVelocity = 0f;
            ResetFollowDistance();
        }

        EnsureExternalControllers();
        if (externalControllerCoordinator != null)
        {
            if (target != null)
                externalControllerCoordinator.ApplyTarget(mainCamera, target);
            else
                externalControllerCoordinator.ClearTargets();
        }
    }

    /// <summary>
    /// Kamerayı anında hedefin arkasındaki ideal konuma yerleştirir (spawn/teleport durumları).
    /// </summary>
    public void WarpToTarget()
    {
        if (target == null) return;

        currentYaw = target.eulerAngles.y;
        yawVelocity = 0f;
        ResetFollowDistance();

        Quaternion yawRot = Quaternion.Euler(0f, currentYaw, 0f);
        Vector3 targetPos = target.position;
        Vector3 desiredPos = targetPos + yawRot *
            new Vector3(offset.x, Mathf.Max(offset.y, minHeightAboveTarget), -currentFollowDistance);

        transform.position = desiredPos;

        Vector3 lookTarget = targetPos + Vector3.up * lookAtHeight;
        Vector3 lookDir = lookTarget - transform.position;
        if (lookDir.sqrMagnitude > 0.001f)
        {
            Quaternion targetRot = Quaternion.LookRotation(lookDir, Vector3.up);
            float pitch = targetRot.eulerAngles.x;
            if (pitch > 180f) pitch -= 360f;
            pitch = Mathf.Clamp(pitch, minPitchAngle, maxPitchAngle);
            transform.rotation = Quaternion.Euler(pitch, targetRot.eulerAngles.y, 0f);
        }
    }

    private void ResetFollowDistance()
    {
        currentFollowDistance = Mathf.Max(Mathf.Abs(offset.z), minHorizontalDistance);
        followDistanceVelocity = 0f;
        positionVelocity = Vector3.zero;
        isReversing = false;
        districtAnchorY = target != null ? target.position.y : 0f;
        districtAnchorVelocity = districtOrbitSpeedVelocity = 0f;
        districtOrbitSpeed = targetRb != null ?
            Vector3.ProjectOnPlane(targetRb.linearVelocity, Vector3.up).magnitude * 3.6f : 0f;
        if (districtOrbit && mainCamera != null)
        {
            currentFov = baseFov;
            mainCamera.fieldOfView = baseFov;
        }
    }

    private void TryResolveTarget()
    {
        Transform resolved = VehicleCameraTargetResolver.ResolveDefaultTarget();
        if (resolved != null && resolved != target)
        {
            SetTarget(resolved);
        }
    }

    private void LateUpdate()
    {
        if (IsCinematicOverridden) return;

        if (target == null)
        {
            TryResolveTarget();
            if (target == null) return;
        }

        float deltaTime = Time.deltaTime;
        if (deltaTime <= 0.00001f) return;

        if (districtOrbit)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            StepDistrictOrbit(Mathf.Min(deltaTime, .05f));
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) *
                (1000d / System.Diagnostics.Stopwatch.Frequency);
            districtCameraFrames++;
            districtCameraTotalMs += ms;
            districtCameraMaxMs = System.Math.Max(districtCameraMaxMs, ms);
            return;
        }

        Vector3 targetPos = target.position;

        // Araç hız ve yön verileri
        Vector3 velocity = targetRb != null ? targetRb.linearVelocity : Vector3.zero;
        float speedKmh = velocity.magnitude * 3.6f;
        float localVelZ = target.InverseTransformDirection(velocity).z;

        // S/Down is also the normal forward brake in CarController.
        // Only measured backward motion changes chase-camera mode.
        // A small hysteresis prevents mode chatter near standstill.
        isReversing = isReversing ? localVelZ < -0.05f : localVelZ < -0.25f;

        // 1. YAW (Yatay Dönüş Açısı)
        // Kural: "Geri giderken hareket etmesin kamera"
        // Geri giderken kameranın araç önüne dönmesini veya saçmalamasını önlemek için yaw açısı kilitlenir.
        if (!isReversing)
        {
            float targetYaw = target.eulerAngles.y;
            currentYaw = Mathf.SmoothDampAngle(currentYaw, targetYaw, ref yawVelocity, yawSmoothTime, Mathf.Infinity, deltaTime);
        }
        else
        {
            yawVelocity = 0f; // Geri viteste yaw sabit kalır
        }

        // 2. MESAFE VE HIZ ZOOM
        float forwardSpeedKmh = Mathf.Max(0f, localVelZ * 3.6f);
        float zoomOut = isReversing ? 0f : (Mathf.Clamp01(forwardSpeedKmh / Mathf.Max(1f, forwardZoomOutSpeedKmh)) * forwardZoomOutExtra);
        float targetDistance = Mathf.Max(Mathf.Abs(offset.z) + zoomOut, minHorizontalDistance);
        float targetHeight = Mathf.Max(offset.y, minHeightAboveTarget);

        Quaternion yawRotation = Quaternion.Euler(0f, currentYaw, 0f);
        // Keep gradual speed zoom, but restore the original soft world-space
        // chase response. Bound the actual gap separately during braking.
        float smoothT = Mathf.InverseLerp(40f, 130f, speedKmh);
        float zoomSmoothTime = Mathf.Max(.45f, Mathf.Lerp(translateSmoothTime, minTranslateSmoothTime, smoothT));
        float previousDistance = currentFollowDistance;
        float smoothedDistance = Mathf.SmoothDamp(currentFollowDistance, targetDistance,
            ref followDistanceVelocity, zoomSmoothTime, MaxFollowDistanceChangePerSecond, deltaTime);
        currentFollowDistance = Mathf.Max(minHorizontalDistance, Mathf.MoveTowards(previousDistance,
            smoothedDistance, MaxFollowDistanceChangePerSecond * deltaTime));
        Vector3 desiredPosition = targetPos + yawRotation *
            new Vector3(offset.x, targetHeight, -currentFollowDistance);
        float chaseTime = isReversing ? .04f :
            Mathf.Max(.01f, Mathf.Lerp(translateSmoothTime, minTranslateSmoothTime, smoothT));
        Vector3 nextPosition = Vector3.SmoothDamp(transform.position, desiredPosition,
            ref positionVelocity, chaseTime, Mathf.Infinity, deltaTime);

        // Permit natural lag, lateral movement and vertical damping, while
        // stopping accumulated camera velocity from diving toward the bumper.
        Vector3 relative = Quaternion.Inverse(yawRotation) * (nextPosition - targetPos);
        float minimumGap = Mathf.Max(minHorizontalDistance, currentFollowDistance - .45f);
        if (relative.z > -minimumGap)
        {
            relative.z = -minimumGap;
            Vector3 localVelocity = Quaternion.Inverse(yawRotation) * positionVelocity;
            localVelocity.z = Mathf.Min(0f, localVelocity.z);
            positionVelocity = yawRotation * localVelocity;
        }
        if (relative.y < minHeightAboveTarget)
        {
            relative.y = minHeightAboveTarget;
            positionVelocity.y = Mathf.Max(0f, positionVelocity.y);
        }
        transform.position = targetPos + yawRotation * relative;

        // 4. ROTASYON (LOOK AT & PITCH CLAMP)
        // Kameranın arabanın tavanına dik bakması (yere bakması) maxPitchAngle ile engellenir!
        Vector3 lookTarget = targetPos + Vector3.up * lookAtHeight;
        Vector3 lookDir = lookTarget - transform.position;
        if (lookDir.sqrMagnitude > 0.001f)
        {
            Quaternion targetRot = Quaternion.LookRotation(lookDir, Vector3.up);
            float pitch = targetRot.eulerAngles.x;
            if (pitch > 180f) pitch -= 360f;
            pitch = Mathf.Clamp(pitch, minPitchAngle, maxPitchAngle);
            Quaternion desiredRot = Quaternion.Euler(pitch, targetRot.eulerAngles.y, 0f);
            transform.rotation = Quaternion.Slerp(transform.rotation, desiredRot, deltaTime * 18f);
        }

        // 6. SPEED FOV
        if (enableSpeedFov && mainCamera != null)
        {
            float targetFov = baseFov;
            float t = Mathf.Clamp01(speedKmh / Mathf.Max(1f, fovMaxSpeedKmh));
            targetFov = Mathf.Lerp(baseFov, maxSpeedFov, t);
            // No discontinuous 10km/h threshold or large-frame lerp snap.
            currentFov = Mathf.Lerp(currentFov, targetFov, 1f - Mathf.Exp(-Mathf.Max(.01f, fovLerpSpeed) * deltaTime));
            currentFov = Mathf.Clamp(currentFov, Mathf.Min(baseFov, maxSpeedFov), Mathf.Max(baseFov, maxSpeedFov));
            mainCamera.fieldOfView = currentFov;
        }
    }

    private void StepDistrictOrbit(float dt)
    {
        Vector3 root = target.position; // interpolated render pose
        Vector3 heading = Vector3.ProjectOnPlane(target.forward, Vector3.up);
        // A single continuous yaw response, no steering/brake/reverse
        // transition changes the camera spring or resets its momentum.
        if (heading.sqrMagnitude > .01f)
        {
            float desiredYaw = Mathf.Atan2(heading.x, heading.z) * Mathf.Rad2Deg;
            currentYaw = Mathf.SmoothDampAngle(currentYaw, desiredYaw, ref yawVelocity,
                Mathf.Max(.16f, yawSmoothTime), 360f, dt);
        }

        float planarSpeed = targetRb != null ?
            Vector3.ProjectOnPlane(targetRb.linearVelocity, Vector3.up).magnitude * 3.6f : 0f;
        districtOrbitSpeed = Mathf.SmoothDamp(districtOrbitSpeed, planarSpeed,
            ref districtOrbitSpeedVelocity, .4f, Mathf.Infinity, dt);
        float desiredDistance = Mathf.Max(minHorizontalDistance, Mathf.Abs(offset.z) +
            Mathf.Clamp01(districtOrbitSpeed / Mathf.Max(1f, forwardZoomOutSpeedKmh)) * Mathf.Max(0f, forwardZoomOutExtra));
        float previous = currentFollowDistance;
        float next = Mathf.SmoothDamp(previous, desiredDistance, ref followDistanceVelocity,
            .55f, .8f, dt);
        currentFollowDistance = Mathf.Max(Mathf.Max(minHorizontalDistance, Mathf.Abs(offset.z)),
            Mathf.MoveTowards(previous, next, .8f * dt));

        // Smooth height independently; never interpolate the camera along a
        // chord inside the horizontal orbit on direction changes.
        districtAnchorY = Mathf.SmoothDamp(districtAnchorY, root.y, ref districtAnchorVelocity,
            .16f, Mathf.Infinity, dt);
        districtAnchorY = Mathf.Clamp(districtAnchorY, root.y - .2f, root.y + .2f);
        float height = Mathf.Max(root.y + minHeightAboveTarget,
            districtAnchorY + Mathf.Max(offset.y, minHeightAboveTarget));
        Quaternion orbit = Quaternion.Euler(0f, currentYaw, 0f);
        Vector3 radial = orbit * new Vector3(offset.x, 0f, -currentFollowDistance);
        transform.position = new Vector3(root.x, height, root.z) + radial;
        // Orientation follows the same solved orbit, not a second lagging
        // world-space rotation. Yaw and height still have natural easing.
        Vector3 look = new Vector3(root.x, districtAnchorY + lookAtHeight, root.z) - transform.position;
        if (look.sqrMagnitude > .001f)
        {
            Quaternion rotation = Quaternion.LookRotation(look, Vector3.up);
            float pitch = Mathf.DeltaAngle(0f, rotation.eulerAngles.x);
            transform.rotation = Quaternion.Euler(Mathf.Clamp(pitch, minPitchAngle, maxPitchAngle),
                rotation.eulerAngles.y, 0f);
        }

        // Hold the existing base FOV for this preview isolation test, so
        // apparent zoom cannot be confused with physical radius or stalls.
        if (mainCamera != null && !Mathf.Approximately(mainCamera.fieldOfView, baseFov))
            mainCamera.fieldOfView = baseFov;
        float gap = radial.magnitude;
        districtMinGap = Mathf.Min(districtMinGap, gap);
        districtMaxGap = Mathf.Max(districtMaxGap, gap);
        if (districtCameraFrames > 0)
            districtMaxGapChange = Mathf.Max(districtMaxGapChange, Mathf.Abs(gap - districtPreviousGap));
        districtPreviousGap = gap;
    }

    private void EnsureExternalControllers()
    {
        if (externalControllerCoordinator == null)
        {
            externalControllerCoordinator = new CameraFollowExternalControllerCoordinator();
        }

        externalControllerCoordinator.EnsureControllers(
            mainCamera,
            gameObject,
            target,
            new CameraFollowExternalControllerSettings(
                enableReverseCamera,
                reverseCamOffset,
                reverseCamEuler,
                reverseCamFov,
                new Rect(reverseCamVpX, reverseCamVpY, reverseCamVpW, reverseCamVpH),
                reverseCamStationaryThreshold,
                reverseCamBorderColor,
                reverseCamBorderWidth,
                reverseCamFramePadding,
                reverseCamFadeSpeed,
                reverseCamGradientHeight));
    }
}
