using System.Collections;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// Laat de tutorial uitfaden als de speler op de knop van de ESP32 drukt (T = backup).
/// Tijdens de sensorkalibratie blijft de tutorial staan.
/// Zet dit script op Canvas/Tutorial (heeft een CanvasGroup nodig).
/// </summary>
[RequireComponent(typeof(CanvasGroup))]
public class TutorialFade : MonoBehaviour
{
    [Header("Knop")]
    [Tooltip("Leeg = wordt automatisch gezocht in de scene.")]
    [SerializeField] private ESP32reader esp32Reader;
    [Tooltip("Backup-toets op het toetsenbord.")]
    [SerializeField] private KeyCode backupKey = KeyCode.T;

    [Header("Fade")]
    [SerializeField, Min(0.01f)] private float fadeDuration = 0.75f;
    [Tooltip("Zet het GameObject uit als de fade klaar is.")]
    [SerializeField] private bool disableWhenDone = true;

    [Header("Events")]
    [Tooltip("Wordt aangeroepen als de fade klaar is.")]
    public UnityEvent onHidden;

    private CanvasGroup canvasGroup;
    private bool isFading;
    private bool prevButton = true; // knop die al ingedrukt is bij het laden telt niet

    private void Awake()
    {
        canvasGroup = GetComponent<CanvasGroup>();
    }

    private void OnEnable()
    {
        canvasGroup.alpha = 1f;
        isFading = false;
        prevButton = true;
    }

    private void Update()
    {
        if (esp32Reader == null)
            esp32Reader = FindFirstObjectByType<ESP32reader>();

        // Alleen het moment van indrukken telt, niet vasthouden.
        bool button = esp32Reader != null && esp32Reader.HasButton && esp32Reader.buttonPressed;
        bool buttonDown = button && !prevButton;
        prevButton = button;

        if (buttonDown || Input.GetKeyDown(backupKey))
            Hide();
    }

    /// <summary>Start de fade (doet niets zolang de kalibratie nog bezig is).</summary>
    public void Hide()
    {
        if (isFading || !isActiveAndEnabled) return;
        if (!SensorCalibration.IsReady) return;
        if (InfoScreen.BlocksStart) return; // eerst het infoscherm sluiten

        StartCoroutine(FadeOut());
    }

    private IEnumerator FadeOut()
    {
        isFading = true;
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;

        float startAlpha = canvasGroup.alpha;
        float t = 0f;

        while (t < fadeDuration)
        {
            t += Time.unscaledDeltaTime;
            canvasGroup.alpha = Mathf.Lerp(startAlpha, 0f, t / fadeDuration);
            yield return null;
        }

        canvasGroup.alpha = 0f;
        onHidden?.Invoke();

        if (disableWhenDone)
            gameObject.SetActive(false);
    }
}
