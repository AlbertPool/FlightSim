using UnityEngine;
using System.Globalization;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;

[RequireComponent(typeof(Rigidbody))]
public class PlaneScript : MonoBehaviour
{
    [Header("Vliegtuig")]
    [SerializeField] private float forwardSpeed = 20f;
    [SerializeField] private float forwardAcceleration = 5f;

    [SerializeField] private float verticalSpeed = 5f;
    [SerializeField] private float maxVerticalSpeed = 10f;
    [SerializeField] private float maxHeightMeters = 100f;

    [SerializeField] private float bankedClimbSideSpeed = 0f;
    [SerializeField] private float turnSpeed = 20f;
    [SerializeField] private float maxBankAngle = 30f;
    [SerializeField] private float bankSpeed = 15f;
    [SerializeField] private float oppositeTurnLevelingMultiplier = 1.5f;

    [SerializeField] private float maxPitchAngle = 20f;
    [SerializeField] private float pitchSpeed = 10f;
    [SerializeField] private float oppositePitchLevelingMultiplier = 1.5f;

    [SerializeField] private Transform frontWing;
    [SerializeField] private float frontWingMaxDeflection = 8f;
    [SerializeField] private float frontWingResponseSpeed = 45f;

    [Header("ESP32 Besturing")]
    [SerializeField] private ESP32reader esp32Reader;

    [Header("Kalibratie hoogte (sensor 1)")]
    [Tooltip("Bij deze afstand (cm) of minder: VOL OMLAAG (input -1).")]
    [FormerlySerializedAs("sensorMinCm")]
    [SerializeField] private float hoogteVolOmlaagCm = 3f;
    [Tooltip("Bij deze afstand (cm) of meer: VOL OMHOOG (input +1). Precies in het midden = recht vliegen.")]
    [FormerlySerializedAs("sensorMaxCm")]
    [SerializeField] private float hoogteVolOmhoogCm = 6f;

    [Header("Kalibratie roll links (sensor 2)")]
    [Tooltip("Afstand (cm) als je NIET indrukt. Vanaf hier begint de input (0).")]
    [FormerlySerializedAs("rollLeftReleasedCm")]
    [SerializeField] private float linksLosgelatenCm = 8f;
    [Tooltip("Afstand (cm) als je MAXIMAAL indrukt. Hier is de input vol (1).")]
    [FormerlySerializedAs("rollLeftPressedCm")]
    [SerializeField] private float linksMaxIngedruktCm = 3f;

    [Header("Kalibratie roll rechts (sensor 3)")]
    [Tooltip("Afstand (cm) als je NIET indrukt. Vanaf hier begint de input (0).")]
    [FormerlySerializedAs("rollRightReleasedCm")]
    [SerializeField] private float rechtsLosgelatenCm = 8f;
    [Tooltip("Afstand (cm) als je MAXIMAAL indrukt. Hier is de input vol (1).")]
    [FormerlySerializedAs("rollRightPressedCm")]
    [SerializeField] private float rechtsMaxIngedruktCm = 3f;

    [Header("Roll overig")]
    [Tooltip("Dode zone (0-1): verschil tussen links en rechts kleiner dan dit = geen roll.")]
    [Range(0f, 0.5f)]
    [SerializeField] private float rollDeadzone = 0.1f;
    [Tooltip("Vink aan als links/rechts omgedraaid is.")]
    [SerializeField] private bool invertRoll = false;

    [Tooltip("Kleine marge tegen sensorruis.")]
    [SerializeField] private float sensorMarginCm = 0.05f;

    [Header("Landing")]
    [SerializeField] private float groundCheckDistance = 4f;
    [SerializeField] private LayerMask groundLayers = ~0;
    private const float AutomaticLandingDelay = 2f;
    [SerializeField] private float landingBrakeDeceleration = 15f;
    [SerializeField] private float landingSinkSpeed = 3f;

    [Header("Debug")]
    [SerializeField] private bool debugLogs = true;
    [Tooltip("Hoe vaak (in seconden) de status in de Console komt.")]
    [SerializeField] private float debugInterval = 0.5f;

    private const float ResetHoldDuration = 5f;
    private static bool resetTriggeredWhileButtonHeld;

    private float currentBankAngle;
    private float currentPitchAngle;
    private float currentForwardSpeed;
    private float currentVerticalSpeed;
    private float currentFrontWingAngle;

    private bool engineStarted;
    private bool prevStartButton;
    private float buttonHeldTime;
    private bool isLanding;
    private float timeNearGround;

    private Quaternion frontWingRestRotation;
    private Rigidbody rb;
    private HeightMeter heightMeter;
    private float currentYaw;

    private readonly RaycastHit[] groundHits = new RaycastHit[8];

    // Debug
    private float nextDebugTime;
    private bool prevEspActive;
    private float dbgVertNorm;
    private float dbgRollLeft;
    private float dbgRollRight;

    private bool AllRingsHit => RingManager.Instance != null && RingManager.Instance.AllRingsHit;
    public bool CanLand => engineStarted && AllRingsHit && timeNearGround >= AutomaticLandingDelay;
    public bool IsLanding => isLanding;
    public bool EngineStarted => engineStarted;

    // Wordt aangezet door VerticalOnlyLock (alleen in level 1)
    public bool HorizontalLocked { get; set; }

    void Awake()
    {
        rb = GetComponent<Rigidbody>();
        heightMeter = GetComponent<HeightMeter>();

        if (heightMeter == null)
            heightMeter = gameObject.AddComponent<HeightMeter>();

        currentYaw = transform.eulerAngles.y;

        rb.isKinematic = false;
        rb.useGravity = false;
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        // Reader automatisch zoeken als hij niet in de Inspector is gesleept
        if (esp32Reader == null)
        {
            esp32Reader = FindFirstObjectByType<ESP32reader>();

            if (esp32Reader != null)
                Debug.Log("[Plane] esp32Reader stond leeg, automatisch gevonden op '" + esp32Reader.name + "'.", this);
            else
                Debug.LogError("[Plane] Geen ESP32reader gevonden in de scene! Sleep hem in het veld 'Esp32 Reader' of voeg het script aan een GameObject toe.", this);
        }

        if (frontWing == null)
        {
            foreach (Transform child in GetComponentsInChildren<Transform>(true))
            {
                if (child.name == "Cube.035")
                {
                    frontWing = child;
                    break;
                }
            }
        }

        if (frontWing != null)
        {
            frontWingRestRotation = frontWing.localRotation;
        }
        else
        {
            Debug.LogWarning("[Plane] Front wing Cube.035 niet gevonden.", this);
        }
    }

    void OnEnable()
    {
        SensorCalibration.Calibrated += ApplyCalibration;
    }

    void OnDisable()
    {
        SensorCalibration.Calibrated -= ApplyCalibration;
    }

    void Start()
    {
        currentForwardSpeed = 0f;

        // Knop die al ingedrukt is bij het laden telt niet als 'indrukken'.
        prevStartButton = (esp32Reader != null && esp32Reader.HasButton && esp32Reader.buttonPressed)
            || Input.GetKey(KeyCode.T);

        // Kalibratie uit een eerdere scene meteen toepassen.
        if (SensorCalibration.IsReady && SensorCalibration.Current != null)
            ApplyCalibration(SensorCalibration.Current);

        Debug.Log(SensorCalibration.IsReady
            ? "[Plane] Klaar. Druk op de knop (of T) om de motor te starten."
            : "[Plane] Wacht op sensorkalibratie voordat de motor kan starten.", this);
    }

    // Zet de automatisch gekalibreerde sensorwaardes (cm) in dit vliegtuig.
    public void ApplyCalibration(SensorCalibrationData d)
    {
        if (d == null)
            return;

        if (d.hasHoogte)
        {
            hoogteVolOmlaagCm = d.hoogteVolOmlaagCm;
            hoogteVolOmhoogCm = d.hoogteVolOmhoogCm;
        }

        if (d.hasLinks)
        {
            linksLosgelatenCm = d.linksLosgelatenCm;
            linksMaxIngedruktCm = d.linksMaxIngedruktCm;
        }

        if (d.hasRechts)
        {
            rechtsLosgelatenCm = d.rechtsLosgelatenCm;
            rechtsMaxIngedruktCm = d.rechtsMaxIngedruktCm;
        }

        Debug.Log("[Plane] Kalibratie toegepast: hoogte " + hoogteVolOmlaagCm.ToString("F1", CultureInfo.InvariantCulture)
            + "-" + hoogteVolOmhoogCm.ToString("F1", CultureInfo.InvariantCulture)
            + " cm | links " + linksLosgelatenCm.ToString("F1", CultureInfo.InvariantCulture)
            + "->" + linksMaxIngedruktCm.ToString("F1", CultureInfo.InvariantCulture)
            + " cm | rechts " + rechtsLosgelatenCm.ToString("F1", CultureInfo.InvariantCulture)
            + "->" + rechtsMaxIngedruktCm.ToString("F1", CultureInfo.InvariantCulture) + " cm", this);
    }

    void Update()
    {
        // ESP32-knop = startknop (T blijft de backup); vasthouden reset naar de eerste scene.
        bool espButton = esp32Reader != null && esp32Reader.HasButton && esp32Reader.buttonPressed;
        bool startButtonHeld = espButton || Input.GetKey(KeyCode.T);
        bool startButtonDown = startButtonHeld && !prevStartButton;
        prevStartButton = startButtonHeld;

        if (startButtonHeld)
        {
            buttonHeldTime += Time.unscaledDeltaTime;

            if (!resetTriggeredWhileButtonHeld && buttonHeldTime > ResetHoldDuration)
            {
                resetTriggeredWhileButtonHeld = true;
                Debug.Log("[Plane] Knop langer dan 5 seconden vastgehouden. Eerste scene wordt geladen.", this);
                SceneManager.LoadScene(0);
                return;
            }
        }
        else
        {
            buttonHeldTime = 0f;
            resetTriggeredWhileButtonHeld = false;
        }

        if (startButtonDown)
        {
            if (!engineStarted && !isLanding && InfoScreen.BlocksStart)
            {
                // Deze druk sluit eerst het infoscherm; het vliegtuig start bij de volgende druk.
            }
            else if (!engineStarted && !isLanding && !SensorCalibration.IsReady)
            {
                SensorCalibration.NotifyStartBlocked();
                Debug.Log("[Plane] Start ingedrukt, maar de sensorkalibratie is nog niet klaar.", this);
            }
            else if (!engineStarted && !isLanding)
            {
                engineStarted = true;
                Debug.Log("[Plane] Motor GESTART.", this);

                // Startknop (ESP32-knop of T): instructies wegfaden.
                foreach (TutorialFade tutorial in FindObjectsByType<TutorialFade>(FindObjectsSortMode.None))
                    tutorial.Hide();
            }
        }
    }

    void FixedUpdate()
    {
        heightMeter?.RefreshHeight();

        // Ground check
        if (engineStarted && AllRingsHit && IsNearGround())
        {
            timeNearGround += Time.fixedDeltaTime;
        }
        else
        {
            timeNearGround = 0f;
        }

        if (CanLand)
        {
            engineStarted = false;
            isLanding = true;
            Debug.Log("[Plane] Automatische landing gestart na "
                + AutomaticLandingDelay.ToString("F0", CultureInfo.InvariantCulture) + " seconden bij de grond.", this);
        }

        // Forward movement
        float forwardChangeRate = isLanding
            ? landingBrakeDeceleration
            : forwardAcceleration;

        currentForwardSpeed = Mathf.MoveTowards(
            currentForwardSpeed,
            engineStarted ? forwardSpeed : 0f,
            forwardChangeRate * Time.fixedDeltaTime
        );

        bool espActive = engineStarted &&
                         esp32Reader != null &&
                         esp32Reader.HasReceivedValue;

        if (espActive != prevEspActive)
        {
            prevEspActive = espActive;
            Debug.Log(espActive
                ? "[Plane] ESP32-besturing is nu ACTIEF (hoogte + roll)."
                : "[Plane] ESP32-besturing is nu UIT, toetsenbord actief.", this);
        }

        // Keyboard vertical control
        float verticalInput = engineStarted
            ? Input.GetAxis("Vertical")
            : 0f;

        // ESP32 vertical control (sensor 1)
        if (espActive)
        {
            dbgVertNorm = Mathf.InverseLerp(
                hoogteVolOmlaagCm + sensorMarginCm,
                hoogteVolOmhoogCm - sensorMarginCm,
                esp32Reader.usbValue
            );

            verticalInput = Mathf.Lerp(-1f, 1f, dbgVertNorm);
        }

        // Keyboard horizontal control
        float turnInput = engineStarted
            ? Input.GetAxisRaw("Horizontal")
            : 0f;

        // ESP32 roll control: sensor 2 = links, sensor 3 = rechts
        // Rechts min links: beide evenveel ingedrukt = geen roll.
        // Draait de roll de verkeerde kant op? Zet 'Invert Roll' aan.
        if (espActive && esp32Reader.HasRoll)
        {
            // 0 = losgelaten, 1 = volledig ingedrukt
            dbgRollLeft = esp32Reader.HasRollLeft
                ? Mathf.InverseLerp(linksLosgelatenCm, linksMaxIngedruktCm, esp32Reader.usbValue2)
                : 0f;

            dbgRollRight = esp32Reader.HasRollRight
                ? Mathf.InverseLerp(rechtsLosgelatenCm, rechtsMaxIngedruktCm, esp32Reader.usbValue3)
                : 0f;

            float rollInput = dbgRollRight - dbgRollLeft; // -1 .. 1

            // Dode zone rond 0
            if (Mathf.Abs(rollInput) < rollDeadzone)
            {
                rollInput = 0f;
            }
            else
            {
                rollInput = Mathf.Sign(rollInput)
                    * Mathf.InverseLerp(rollDeadzone, 1f, Mathf.Abs(rollInput));
            }

            if (invertRoll)
                rollInput = -rollInput;

            turnInput = rollInput;
        }

        // Links/rechts geblokkeerd (level 1)
        if (HorizontalLocked)
            turnInput = 0f;

        float targetPitchAngle = -verticalInput * maxPitchAngle;
        float targetBankAngle = -turnInput * maxBankAngle;

        // Pitch leveling
        bool pitchingToOppositeSide =
            !Mathf.Approximately(currentPitchAngle, 0f) &&
            !Mathf.Approximately(targetPitchAngle, 0f) &&
            Mathf.Sign(currentPitchAngle) != Mathf.Sign(targetPitchAngle);

        if (pitchingToOppositeSide)
            targetPitchAngle = 0f;

        // Bank leveling
        bool turningToOppositeSide =
            !Mathf.Approximately(currentBankAngle, 0f) &&
            !Mathf.Approximately(targetBankAngle, 0f) &&
            Mathf.Sign(currentBankAngle) != Mathf.Sign(targetBankAngle);

        if (turningToOppositeSide)
            targetBankAngle = 0f;

        float currentBankSpeed = bankSpeed;
        float currentPitchSpeed = pitchSpeed;

        if (turningToOppositeSide)
            currentBankSpeed *= oppositeTurnLevelingMultiplier;

        if (pitchingToOppositeSide)
            currentPitchSpeed *= oppositePitchLevelingMultiplier;

        currentBankAngle = Mathf.MoveTowards(
            currentBankAngle,
            targetBankAngle,
            currentBankSpeed * Time.fixedDeltaTime
        );

        currentPitchAngle = Mathf.MoveTowards(
            currentPitchAngle,
            targetPitchAngle,
            currentPitchSpeed * Time.fixedDeltaTime
        );

        // Vertical movement
        float targetVerticalSpeed = isLanding
            ? -landingSinkSpeed
            : verticalInput * maxVerticalSpeed;

        currentVerticalSpeed = Mathf.MoveTowards(
            currentVerticalSpeed,
            targetVerticalSpeed,
            verticalSpeed * Time.fixedDeltaTime
        );

        // Front wing
        float targetFrontWingAngle = maxPitchAngle > 0f
            ? Mathf.Clamp(currentPitchAngle / maxPitchAngle, -1f, 1f)
                * frontWingMaxDeflection
            : 0f;

        currentFrontWingAngle = Mathf.MoveTowards(
            currentFrontWingAngle,
            targetFrontWingAngle,
            frontWingResponseSpeed * Time.fixedDeltaTime
        );

        // Banking
        float turnAmount = maxBankAngle > 0f
            ? Mathf.Clamp(-currentBankAngle / maxBankAngle, -1f, 1f)
            : 0f;

        float bankAmount = maxBankAngle > 0f
            ? Mathf.Clamp01(Mathf.Abs(currentBankAngle) / maxBankAngle)
            : 0f;

        float bankedClimbInput = Mathf.Max(0f, verticalInput) * bankAmount;

        Vector3 bankDirection =
            Vector3.ProjectOnPlane(transform.right, Vector3.up).normalized
            * -Mathf.Sign(currentBankAngle);

        // Velocity
        Vector3 velocity =
            transform.forward * currentForwardSpeed +
            Vector3.up * currentVerticalSpeed +
            bankDirection * (bankedClimbInput * bankedClimbSideSpeed);

        if (heightMeter != null)
        {
            float remainingHeight = maxHeightMeters - heightMeter.HeightInMeters;
            float maxUpwardSpeed = Mathf.Max(0f, remainingHeight / Time.fixedDeltaTime);
            velocity.y = Mathf.Min(velocity.y, maxUpwardSpeed);
        }

        // Landing
        if (isLanding && Mathf.Approximately(currentForwardSpeed, 0f))
        {
            isLanding = false;
            currentVerticalSpeed = 0f;
            velocity = Vector3.zero;
            Debug.Log("[Plane] Geland en gestopt.", this);
            RingManager.Instance?.PlaneLanded();
        }

        rb.linearVelocity = velocity;

        // Rotation
        currentYaw += turnAmount * turnSpeed * Time.fixedDeltaTime;

        Quaternion rotation =
            Quaternion.AngleAxis(currentYaw, Vector3.up) *
            Quaternion.AngleAxis(currentBankAngle, Vector3.forward) *
            Quaternion.AngleAxis(currentPitchAngle, Vector3.right);

        rb.MoveRotation(rotation);

        rb.angularVelocity = Vector3.zero;

        if (frontWing != null)
        {
            frontWing.localRotation =
                frontWingRestRotation *
                Quaternion.AngleAxis(currentFrontWingAngle, Vector3.right);
        }

        if (debugLogs && Time.time >= nextDebugTime)
        {
            nextDebugTime = Time.time + debugInterval;
            LogStatus(espActive, verticalInput, turnInput);
        }
    }

    void LogStatus(bool espActive, float verticalInput, float turnInput)
    {
        string reason = "";

        if (!engineStarted) reason = " (motor staat uit, druk de knop of T)";
        else if (esp32Reader == null) reason = " (esp32Reader is LEEG)";
        else if (!esp32Reader.HasReceivedValue) reason = " (nog geen geldige ESP32-data)";

        string msg = "[Plane] motor=" + engineStarted
            + " | ESP actief=" + espActive + reason
            + " | speed=" + currentForwardSpeed.ToString("F1", CultureInfo.InvariantCulture);

        if (espActive)
        {
            msg += " | hoogte sensor=" + esp32Reader.usbValue.ToString("F2", CultureInfo.InvariantCulture)
                + " cm -> norm=" + dbgVertNorm.ToString("F2", CultureInfo.InvariantCulture)
                + " -> vertical=" + verticalInput.ToString("F2", CultureInfo.InvariantCulture)
                + " | roll L=" + esp32Reader.usbValue2.ToString("F2", CultureInfo.InvariantCulture)
                + " cm (" + dbgRollLeft.ToString("F2", CultureInfo.InvariantCulture) + ")"
                + " R=" + esp32Reader.usbValue3.ToString("F2", CultureInfo.InvariantCulture)
                + " cm (" + dbgRollRight.ToString("F2", CultureInfo.InvariantCulture) + ")"
                + " -> turn=" + turnInput.ToString("F2", CultureInfo.InvariantCulture);
        }
        else
        {
            msg += " | toetsenbord vertical=" + verticalInput.ToString("F2", CultureInfo.InvariantCulture)
                + " turn=" + turnInput.ToString("F2", CultureInfo.InvariantCulture);
        }

        msg += " | pitch=" + currentPitchAngle.ToString("F1", CultureInfo.InvariantCulture)
            + " bank=" + currentBankAngle.ToString("F1", CultureInfo.InvariantCulture);

        Debug.Log(msg, this);
    }

    private bool IsNearGround()
    {
        int hitCount = Physics.RaycastNonAlloc(
            transform.position,
            Vector3.down,
            groundHits,
            groundCheckDistance,
            groundLayers,
            QueryTriggerInteraction.Ignore
        );

        for (int i = 0; i < hitCount; i++)
        {
            if (groundHits[i].collider.attachedRigidbody != rb)
                return true;
        }

        return false;
    }

    void OnDrawGizmosSelected()
    {
        Gizmos.color = Application.isPlaying && CanLand
            ? Color.green
            : Color.yellow;

        Gizmos.DrawLine(
            transform.position,
            transform.position + Vector3.down * groundCheckDistance
        );
    }
}
