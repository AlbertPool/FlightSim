using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

// Gekalibreerde waardes van de drie ESP32-afstandssensoren (alles in cm).
[Serializable]
public class SensorCalibrationData
{
    public float hoogteVolOmlaagCm;
    public float hoogteVolOmhoogCm;
    public float linksLosgelatenCm;
    public float linksMaxIngedruktCm;
    public float rechtsLosgelatenCm;
    public float rechtsMaxIngedruktCm;

    public bool hasHoogte;
    public bool hasLinks;
    public bool hasRechts;
}

// Automatische kalibratie van de ESP32-sensoren.
//
// - Maakt zichzelf automatisch aan bij het starten van de game (geen scene-setup nodig)
//   en blijft bestaan in alle scenes (DontDestroyOnLoad).
// - Zodra er een ESP32reader in de scene is en er nog niet gekalibreerd is, verschijnt
//   de kalibratie-UI. Het vliegtuig kan pas starten (T) als de kalibratie klaar is.
// - De waardes worden in elke scene toegepast op PlaneScript en opgeslagen in PlayerPrefs.
public class SensorCalibration : MonoBehaviour
{
    public static SensorCalibration Instance { get; private set; }

    // True zodra het vliegtuig mag starten.
    public static bool IsReady => Instance == null || Instance.calibrated;

    // Huidige kalibratie (null = geen sensorwaardes, PlaneScript houdt dan zijn Inspector-waardes).
    public static SensorCalibrationData Current => Instance != null ? Instance.data : null;

    // Wordt aangeroepen zodra een (nieuwe) kalibratie klaar is.
    public static event Action<SensorCalibrationData> Calibrated;

    [Header("Kalibratie")]
    [Tooltip("Hoe lang (s) je stil moet houden bij 'loslaten'.")]
    public float holdSeconds = 1.5f;
    [Tooltip("Zoveel cm mag de waarde schommelen en nog als 'stil' tellen.")]
    public float stableToleranceCm = 0.6f;
    [Tooltip("Hoe lang (s) er gemeten wordt nadat je begint te bewegen.")]
    public float sweepSeconds = 4f;
    [Tooltip("Minimaal verschil (cm) tussen losgelaten en ingedrukt / omlaag en omhoog.")]
    public float minTravelCm = 1.5f;
    [Tooltip("Hoeveel % van de uiterste metingen als ruis wordt genegeerd.")]
    [Range(0f, 20f)] public float outlierPercent = 3f;

    [Header("Opslaan")]
    [Tooltip("Aan: de laatst opgeslagen kalibratie wordt bij het opstarten direct gebruikt (geen kalibratie nodig).")]
    public bool useSavedOnLaunch = false;
    [Tooltip("Aan: bij het laden van deze scene wordt de kalibratie gewist (bv. menu = nieuwe speler). Leeg = nooit.")]
    public string resetOnScene = "";

    [Header("Toetsen")]
    public KeyCode recalibrateKey = KeyCode.C;
    [Tooltip("Overslaan (testen met toetsenbord). Gebruikt opgeslagen of Inspector-waardes.")]
    public KeyCode skipKey = KeyCode.K;
    public bool allowSkip = true;

    [Header("UI")]
    public bool showUI = true;
    [Tooltip("Hoe lang (s) het 'klaar'-scherm zichtbaar blijft.")]
    public float doneScreenSeconds = 2.5f;

    const string PrefsKey = "ESP32_SensorCalibration";

    enum Step { WaitForSensor, Released, Left, Right, Height, Done }

    private Step step = Step.WaitForSensor;
    private bool calibrated;
    private SensorCalibrationData data;
    private SensorCalibrationData working;

    private ESP32reader reader;
    private float nextReaderSearch;

    // Meetstatus van de huidige stap
    private float stepStartTime;
    private float connectedSince = -1f;
    private float stableSince;
    private float anchorL, anchorR;
    private double sumL, sumR;
    private int countL, countR;
    private bool sweepStarted;
    private float sweepStartTime;
    private float sweepBaseline;
    private readonly List<float> samples = new List<float>();
    private string warning = "";
    private float progress;
    private float doneTime;
    private float blockedMessageUntil;

    // UI
    private Texture2D texWhite;
    private GUIStyle titleStyle, textStyle, smallStyle, warnStyle;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (Instance != null)
            return;

        SensorCalibration existing = FindFirstObjectByType<SensorCalibration>();
        if (existing != null)
            return;

        new GameObject("SensorCalibration").AddComponent<SensorCalibration>();
    }

    void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        transform.SetParent(null);
        DontDestroyOnLoad(gameObject);

        if (useSavedOnLaunch && TryLoad(out SensorCalibrationData saved))
        {
            data = saved;
            calibrated = true;
            step = Step.Done;
            doneTime = -999f;
            Debug.Log("[Kalibratie] Opgeslagen kalibratie geladen: " + Describe(data));
        }
        else
        {
            StartCalibration();
        }

        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    void OnDestroy()
    {
        if (Instance == this)
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            Instance = null;
        }
    }

    void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        reader = null;
        nextReaderSearch = 0f;
        connectedSince = -1f;

        if (!string.IsNullOrEmpty(resetOnScene) && scene.name == resetOnScene)
        {
            Debug.Log("[Kalibratie] Scene '" + scene.name + "' geladen: kalibratie gewist voor de volgende speler.");
            calibrated = false;
            data = null;
            StartCalibration();
        }
        else if (!calibrated)
        {
            // Opnieuw beginnen: de reader van de vorige scene bestaat niet meer.
            StartCalibration();
        }
    }

    // ---------------------------------------------------------------- publieke API

    public static void Recalibrate()
    {
        if (Instance != null)
        {
            Instance.calibrated = false;
            Instance.StartCalibration();
        }
    }

    // Laat de UI kort melden dat het vliegtuig nog niet kan starten.
    public static void NotifyStartBlocked()
    {
        if (Instance != null)
            Instance.blockedMessageUntil = Time.unscaledTime + 2f;
    }

    // ---------------------------------------------------------------- logica

    void StartCalibration()
    {
        working = new SensorCalibrationData();
        warning = "";
        GoTo(Step.WaitForSensor);
    }

    void GoTo(Step next)
    {
        step = next;
        stepStartTime = Time.unscaledTime;
        progress = 0f;
        ResetStable();
        sweepStarted = false;
        samples.Clear();
    }

    void ResetStable()
    {
        stableSince = Time.unscaledTime;
        sumL = sumR = 0;
        countL = countR = 0;
        anchorL = reader != null ? reader.targetValue2 : 0f;
        anchorR = reader != null ? reader.targetValue3 : 0f;
    }

    void Update()
    {
        if (reader == null && Time.unscaledTime >= nextReaderSearch)
        {
            reader = FindFirstObjectByType<ESP32reader>(FindObjectsInactive.Include);
            nextReaderSearch = Time.unscaledTime + 0.5f;

            // Staat de ESP32reader uit (vinkje in de Inspector of GameObject inactief),
            // dan zoekt hij nooit naar de ESP32. Daarom hier automatisch aanzetten.
            if (reader != null && (!reader.enabled || !reader.gameObject.activeInHierarchy))
            {
                Debug.LogWarning("[Kalibratie] ESP32reader op '" + reader.name + "' stond UIT. Automatisch aangezet zodat hij de ESP32 gaat zoeken.", reader);
                reader.gameObject.SetActive(true);
                reader.enabled = true;
            }
        }

        HandleKeys();

        if (calibrated || reader == null)
            return;

        switch (step)
        {
            case Step.WaitForSensor: UpdateWait(); break;
            case Step.Released:      UpdateReleased(); break;
            case Step.Left:          UpdateSweep(reader.HasRollLeft && working.hasLinks, reader.targetValue2, Step.Right); break;
            case Step.Right:         UpdateSweep(reader.HasRollRight && working.hasRechts, reader.targetValue3, Step.Height); break;
            case Step.Height:        UpdateSweep(reader.HasHeight, reader.targetValue, Step.Done); break;
        }
    }

    void HandleKeys()
    {
        if (reader == null)
            return;

        if (Input.GetKeyDown(recalibrateKey) && calibrated && !PlaneIsFlying())
        {
            Debug.Log("[Kalibratie] Opnieuw kalibreren...");
            Recalibrate();
        }

        if (allowSkip && !calibrated && Input.GetKeyDown(skipKey))
        {
            if (TryLoad(out SensorCalibrationData saved))
                data = saved;

            Debug.Log("[Kalibratie] Overgeslagen. " + (data != null
                ? "Opgeslagen waardes worden gebruikt: " + Describe(data)
                : "Waardes uit de Inspector van PlaneScript worden gebruikt."));

            Finish(saveToPrefs: false);
        }
    }

    bool PlaneIsFlying()
    {
        PlaneScript plane = FindFirstObjectByType<PlaneScript>();
        return plane != null && plane.EngineStarted;
    }

    void UpdateWait()
    {
        if (!reader.HasReceivedValue)
        {
            connectedSince = -1f;
            return;
        }

        if (connectedSince < 0f)
            connectedSince = Time.unscaledTime;

        // Even wachten zodat alle sensoren hun eerste waarde hebben gestuurd.
        progress = Mathf.Clamp01((Time.unscaledTime - connectedSince) / 1f);
        if (progress >= 1f)
            GoTo(Step.Released);
    }

    // Stap 1: alles loslaten en stilhouden -> rustwaarde links en rechts.
    void UpdateReleased()
    {
        bool hasL = reader.HasRollLeft;
        bool hasR = reader.HasRollRight;

        if (!hasL && !hasR)
        {
            GoTo(Step.Height);
            return;
        }

        float l = reader.targetValue2;
        float r = reader.targetValue3;

        bool moved = (hasL && Mathf.Abs(l - anchorL) > stableToleranceCm) ||
                     (hasR && Mathf.Abs(r - anchorR) > stableToleranceCm);

        if (moved)
        {
            ResetStable();
            warning = "Houd stil...";
            return;
        }

        if (hasL) { sumL += l; countL++; }
        if (hasR) { sumR += r; countR++; }

        progress = Mathf.Clamp01((Time.unscaledTime - stableSince) / holdSeconds);
        if (progress < 1f)
            return;

        warning = "";
        working.hasLinks = hasL && countL > 0;
        working.hasRechts = hasR && countR > 0;
        if (working.hasLinks) working.linksLosgelatenCm = (float)(sumL / countL);
        if (working.hasRechts) working.rechtsLosgelatenCm = (float)(sumR / countR);

        GoTo(working.hasLinks ? Step.Left : working.hasRechts ? Step.Right : Step.Height);
    }

    // Stap 2-4: bewegen; de meting start zodra je begint te bewegen en duurt sweepSeconds.
    void UpdateSweep(bool hasSensor, float value, Step next)
    {
        if (!hasSensor)
        {
            GoTo(next);
            if (next == Step.Done) Finish(saveToPrefs: true);
            return;
        }

        if (!sweepStarted)
        {
            if (samples.Count == 0)
                sweepBaseline = value;
            samples.Add(value);

            // Pas beginnen met meten als er echt bewogen wordt.
            if (Mathf.Abs(value - sweepBaseline) < minTravelCm * 0.5f)
            {
                if (samples.Count > 300) samples.RemoveAt(0);
                return;
            }

            sweepStarted = true;
            sweepStartTime = Time.unscaledTime;
            samples.Clear();
            samples.Add(sweepBaseline);
            warning = "";
        }

        samples.Add(value);
        progress = Mathf.Clamp01((Time.unscaledTime - sweepStartTime) / sweepSeconds);
        if (progress < 1f)
            return;

        GetRange(out float low, out float high);

        if (step == Step.Height)
        {
            if (high - low < minTravelCm)
            {
                RetrySweep("Te weinig verschil (" + F(high - low) + " cm). Beweeg verder omlaag en omhoog.");
                return;
            }
            working.hasHoogte = true;
            working.hoogteVolOmlaagCm = low;
            working.hoogteVolOmhoogCm = high;
        }
        else
        {
            bool left = step == Step.Left;
            float released = left ? working.linksLosgelatenCm : working.rechtsLosgelatenCm;
            // Ingedrukt = de uiterste waarde die het verst van 'losgelaten' ligt.
            float pressed = Mathf.Abs(low - released) > Mathf.Abs(high - released) ? low : high;

            if (Mathf.Abs(pressed - released) < minTravelCm)
            {
                RetrySweep("Te weinig verschil (" + F(Mathf.Abs(pressed - released)) + " cm). Druk dieper in.");
                return;
            }

            if (left) working.linksMaxIngedruktCm = pressed;
            else working.rechtsMaxIngedruktCm = pressed;
        }

        GoTo(next);
        if (next == Step.Done)
            Finish(saveToPrefs: true);
    }

    void RetrySweep(string message)
    {
        Step current = step;
        GoTo(current);
        warning = message;
    }

    // Laagste en hoogste meting, zonder de uitschieters.
    void GetRange(out float low, out float high)
    {
        samples.Sort();
        int n = samples.Count;
        int cut = Mathf.Clamp(Mathf.FloorToInt(n * outlierPercent / 100f), 0, Mathf.Max(0, n / 2 - 1));
        low = samples[cut];
        high = samples[n - 1 - cut];
    }

    void Finish(bool saveToPrefs)
    {
        if (saveToPrefs)
        {
            data = working;
            PlayerPrefs.SetString(PrefsKey, JsonUtility.ToJson(data));
            PlayerPrefs.Save();
            Debug.Log("[Kalibratie] Klaar en opgeslagen: " + Describe(data));
        }

        calibrated = true;
        step = Step.Done;
        doneTime = Time.unscaledTime;
        warning = "";

        if (data != null)
            Calibrated?.Invoke(data);
    }

    static bool TryLoad(out SensorCalibrationData loaded)
    {
        loaded = null;
        string json = PlayerPrefs.GetString(PrefsKey, "");
        if (string.IsNullOrEmpty(json))
            return false;

        try { loaded = JsonUtility.FromJson<SensorCalibrationData>(json); }
        catch { loaded = null; }
        return loaded != null;
    }

    static string F(float v) => v.ToString("F1", CultureInfo.InvariantCulture);

    static string Describe(SensorCalibrationData d)
    {
        string s = "";
        if (d.hasHoogte) s += "hoogte " + F(d.hoogteVolOmlaagCm) + "-" + F(d.hoogteVolOmhoogCm) + " cm  ";
        if (d.hasLinks) s += "links los " + F(d.linksLosgelatenCm) + " / in " + F(d.linksMaxIngedruktCm) + " cm  ";
        if (d.hasRechts) s += "rechts los " + F(d.rechtsLosgelatenCm) + " / in " + F(d.rechtsMaxIngedruktCm) + " cm";
        return s.Length > 0 ? s.Trim() : "(geen sensoren)";
    }

    // ---------------------------------------------------------------- UI

    void OnGUI()
    {
        if (!showUI || reader == null)
            return;

        EnsureStyles();

        float scale = Screen.height / 1080f;
        GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
        float w = Screen.width / scale;
        float h = 1080f;

        bool showDone = calibrated && Time.unscaledTime - doneTime < doneScreenSeconds;

        if (calibrated && !showDone)
            return;

        // Donkere achtergrond
        DrawRect(new Rect(0, 0, w, h), new Color(0f, 0f, 0f, 0.55f));

        Rect panel = new Rect(w / 2f - 420f, h / 2f - 270f, 840f, 540f);
        DrawRect(panel, new Color(0.08f, 0.1f, 0.14f, 0.95f));
        DrawRect(new Rect(panel.x, panel.y, panel.width, 6f), new Color(0.25f, 0.65f, 1f));

        float x = panel.x + 40f;
        float y = panel.y + 30f;
        float cw = panel.width - 80f;

        GUI.Label(new Rect(x, y, cw, 50f), "Sensorkalibratie", titleStyle);
        y += 56f;

        GetStepText(out string stepLabel, out string instruction);
        GUI.Label(new Rect(x, y, cw, 30f), stepLabel, smallStyle);
        y += 32f;
        GUI.Label(new Rect(x, y, cw, 70f), instruction, textStyle);
        y += 80f;

        // Voortgangsbalk
        Rect bar = new Rect(x, y, cw, 26f);
        DrawRect(bar, new Color(1f, 1f, 1f, 0.12f));
        float p = showDone ? 1f : progress;
        DrawRect(new Rect(bar.x, bar.y, bar.width * p, bar.height),
                 showDone ? new Color(0.3f, 0.85f, 0.4f) : new Color(0.25f, 0.65f, 1f));
        y += 40f;

        string warn = warning;
        if (Time.unscaledTime < blockedMessageUntil)
            warn = "Het vliegtuig kan pas starten als de kalibratie klaar is.";
        GUI.Label(new Rect(x, y, cw, 30f), warn, warnStyle);
        y += 44f;

        // Live sensorwaardes + gemeten waardes
        SensorCalibrationData shown = showDone && data != null ? data : working;
        DrawSensorRow(x, ref y, cw, "Hoogte", reader.HasHeight, reader.targetValue,
            shown != null && shown.hasHoogte
                ? "omlaag " + F(shown.hoogteVolOmlaagCm) + "  /  omhoog " + F(shown.hoogteVolOmhoogCm) + " cm" : "-");
        DrawSensorRow(x, ref y, cw, "Links", reader.HasRollLeft, reader.targetValue2,
            RollText(shown, true));
        DrawSensorRow(x, ref y, cw, "Rechts", reader.HasRollRight, reader.targetValue3,
            RollText(shown, false));

        string footer = reader.StatusText;
        if (!calibrated && allowSkip)
            footer += "     |     " + skipKey + " = overslaan (toetsenbord)";
        GUI.Label(new Rect(x, panel.yMax - 46f, cw, 30f), footer, smallStyle);
    }

    string RollText(SensorCalibrationData d, bool left)
    {
        if (d == null) return "-";
        if (left && d.hasLinks)
            return "los " + F(d.linksLosgelatenCm) + "  /  ingedrukt " +
                   (calibrated || step > Step.Left ? F(d.linksMaxIngedruktCm) : "...") + " cm";
        if (!left && d.hasRechts)
            return "los " + F(d.rechtsLosgelatenCm) + "  /  ingedrukt " +
                   (calibrated || step > Step.Right ? F(d.rechtsMaxIngedruktCm) : "...") + " cm";
        return "-";
    }

    void GetStepText(out string label, out string instruction)
    {
        if (calibrated)
        {
            label = "Klaar";
            instruction = "Kalibratie voltooid! Druk op T om de motor te starten.\n(" + recalibrateKey + " = opnieuw kalibreren)";
            return;
        }

        switch (step)
        {
            case Step.WaitForSensor:
                label = "Stap 0 / 4";
                instruction = reader.HasReceivedValue ? "ESP32 gevonden, sensoren lezen..." : "Wachten op de ESP32...\nControleer de USB-kabel.";
                break;
            case Step.Released:
                label = "Stap 1 / 4  -  Rustpositie";
                instruction = "Laat LINKS en RECHTS los en houd je handen stil.";
                break;
            case Step.Left:
                label = "Stap 2 / 4  -  Roll links";
                instruction = sweepStarted ? "Blijf LINKS een paar keer helemaal indrukken..." : "Druk LINKS een paar keer helemaal in.";
                break;
            case Step.Right:
                label = "Stap 3 / 4  -  Roll rechts";
                instruction = sweepStarted ? "Blijf RECHTS een paar keer helemaal indrukken..." : "Druk RECHTS een paar keer helemaal in.";
                break;
            case Step.Height:
                label = "Stap 4 / 4  -  Hoogte";
                instruction = sweepStarted ? "Blijf rustig helemaal OMLAAG en OMHOOG bewegen..." : "Beweeg de hoogtesensor helemaal OMLAAG en helemaal OMHOOG.";
                break;
            default:
                label = "";
                instruction = "";
                break;
        }
    }

    void DrawSensorRow(float x, ref float y, float w, string name, bool has, float live, string captured)
    {
        GUI.Label(new Rect(x, y, 130f, 30f), name, textStyle);
        GUI.Label(new Rect(x + 130f, y, 170f, 30f), has ? F(live) + " cm" : "geen data", textStyle);
        GUI.Label(new Rect(x + 300f, y, w - 300f, 30f), captured, smallStyle);
        y += 38f;
    }

    void DrawRect(Rect r, Color c)
    {
        Color old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, texWhite);
        GUI.color = old;
    }

    void EnsureStyles()
    {
        if (texWhite == null)
        {
            texWhite = new Texture2D(1, 1);
            texWhite.SetPixel(0, 0, Color.white);
            texWhite.Apply();
        }

        if (titleStyle != null)
            return;

        titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 40, fontStyle = FontStyle.Bold };
        titleStyle.normal.textColor = Color.white;

        textStyle = new GUIStyle(GUI.skin.label) { fontSize = 26, wordWrap = true };
        textStyle.normal.textColor = Color.white;

        smallStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, wordWrap = true };
        smallStyle.normal.textColor = new Color(0.75f, 0.8f, 0.9f);

        warnStyle = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
        warnStyle.normal.textColor = new Color(1f, 0.75f, 0.3f);
    }
}
