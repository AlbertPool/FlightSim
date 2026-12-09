using UnityEngine;

/// <summary>
/// Infoscherm (bv. over Clement) dat verdwijnt als je op de startknop van de ESP32 drukt (T = backup).
/// Daarna worden de objecten in 'Show When Closed' aangezet (bv. de Canvas met de tutorial).
/// Zolang dit scherm open is, start het vliegtuig niet en fadet de tutorial niet.
/// Zet dit script op het GameObject 'Info'.
/// </summary>
public class InfoScreen : MonoBehaviour
{
    [Tooltip("Deze objecten worden aangezet als het infoscherm sluit (bv. Canvas met de tutorial).")]
    [SerializeField] private GameObject[] showWhenClosed;

    [Tooltip("Leeg = wordt automatisch gezocht in de scene.")]
    [SerializeField] private ESP32reader esp32Reader;
    [Tooltip("Backup-toets op het toetsenbord.")]
    [SerializeField] private KeyCode backupKey = KeyCode.T;

    private static int openCount;
    private static int closedFrame = -1;

    /// <summary>True als een infoscherm open is (of dit frame net gesloten is): dan niet starten.</summary>
    public static bool BlocksStart => openCount > 0 || closedFrame == Time.frameCount;

    private bool prevButton = true; // knop die al ingedrukt is bij het laden telt niet

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        openCount = 0;
        closedFrame = -1;
    }

    private void OnEnable()
    {
        openCount++;
        prevButton = true;
    }

    private void OnDisable()
    {
        openCount = Mathf.Max(0, openCount - 1);
    }

    private void Update()
    {
        if (esp32Reader == null)
            esp32Reader = FindFirstObjectByType<ESP32reader>();

        bool button = esp32Reader != null && esp32Reader.HasButton && esp32Reader.buttonPressed;
        bool buttonDown = button && !prevButton;
        prevButton = button;

        // Tijdens het kalibreren blijft het scherm staan.
        if (!SensorCalibration.IsReady)
            return;

        if (buttonDown || Input.GetKeyDown(backupKey))
            Close();
    }

    /// <summary>Sluit het infoscherm en zet de volgende objecten aan.</summary>
    public void Close()
    {
        closedFrame = Time.frameCount;

        foreach (GameObject go in showWhenClosed)
            if (go != null)
                go.SetActive(true);

        gameObject.SetActive(false);
    }
}
