
using UnityEngine;
using System;
using System.IO.Ports;
using System.Globalization;
using System.Threading;
using System.Collections.Generic;

// Leest de ESP32 (3 afstandssensoren + knop) via USB-serieel.
//
// Snel verbinden:
// - De verbinding start al bij het opstarten van de game (ook in het menu) en blijft
//   open over alle scenes heen. Een nieuw level hoeft dus niet opnieuw te zoeken.
// - De laatst werkende COM-poort wordt onthouden (PlayerPrefs) en als eerste geprobeerd.
// - Eerst een snelle poging zonder de ESP32 te resetten (DTR/RTS uit, geen opstartwachttijd):
//   zodra er 2 geldige regels binnenkomen is hij verbonden (meestal < 1 s).
// - Lukt dat niet, dan de oude, langzamere methode (ESP32 resetten en wachten tot hij opstart).
public class ESP32reader : MonoBehaviour
{
    [Header("Sensor 1 - Hoogte")]
    public float usbValue;
    public float targetValue;

    [Header("Sensor 2 - Roll links")]
    public float usbValue2;
    public float targetValue2;

    [Header("Sensor 3 - Roll rechts")]
    public float usbValue3;
    public float targetValue3;

    [Header("Knop")]
    public bool buttonPressed;
    public bool HasButton { get; private set; }

    [Header("Instellingen")]
    public float smoothSpeed = 5f;
    [Tooltip("Wachttijd (s) tussen zoekrondes als er niets gevonden is.")]
    public float retryDelay = 0.3f;
    public string preferredPort = "";
    [Tooltip("Snelle poging: zo lang (s) wachten op data zonder de ESP32 te resetten.")]
    public float quickProbeTimeout = 1f;
    [Tooltip("Langzame poging: wachttijd (s) na het resetten van de ESP32.")]
    public float bootWaitSeconds = 1.5f;
    [Tooltip("Langzame poging: zo lang (s) wachten op data na het opstarten.")]
    public float handshakeTimeout = 3f;
    [Tooltip("Geen geldige data binnen deze tijd = verbinding opnieuw opzetten.")]
    public float dataTimeout = 5f;

    [Tooltip("Startwaarde voor DTR/RTS bij de langzame poging. Het script probeert daarna automatisch ook de andere stand.")]
    public bool enableDtrRts = true;

    [Header("Debug")]
    public bool debugLogs = true;

    public bool HasHeight { get; private set; }
    public bool HasRollLeft { get; private set; }
    public bool HasRollRight { get; private set; }
    public bool HasRoll => HasRollLeft || HasRollRight;
    public bool HasReceivedValue => HasHeight || HasRoll;

    public string StatusText =>
        s_connected ? "Verbonden met " + s_currentPort : "Zoekt naar ESP32...";

    // ------------------------------------------------------------ gedeelde verbinding
    // Static: blijft bestaan als de scene wisselt.

    const string PrefsPortKey = "ESP32_LastPort";

    static Thread s_worker;
    static volatile bool s_running;
    static volatile bool s_connected;
    static string s_currentPort = "";
    static string s_lastGoodPort = "";
    static string s_savedPort = "";
    static readonly List<SerialPort> s_openPorts = new List<SerialPort>();

    static readonly object s_dataLock = new object();
    static float s_height, s_rollL, s_rollR;
    static bool s_button;
    static bool s_hasHeight, s_hasRollL, s_hasRollR, s_hasButton;

    // Instellingen voor de verbindingsthread (gekopieerd van de reader in de scene).
    static string s_preferredPort = "";
    static float s_retryInterval = 0.3f;
    static float s_quickTimeout = 1f;
    static float s_bootWait = 1.5f;
    static float s_handshakeTimeout = 3f;
    static float s_dataTimeout = 5f;
    static bool s_dtrDefault = true;
    static bool s_debug = true;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void StartAtLaunch()
    {
        s_lastGoodPort = PlayerPrefs.GetString(PrefsPortKey, "");
        s_savedPort = s_lastGoodPort;

        lock (s_dataLock)
        {
            s_hasHeight = s_hasRollL = s_hasRollR = s_hasButton = false;
        }

        Application.quitting -= StopConnection;
        Application.quitting += StopConnection;

        StartConnection();
    }

    static void StartConnection()
    {
        if (s_worker != null && s_worker.IsAlive)
            return;

        s_running = true;
        s_worker = new Thread(ConnectionLoop);
        s_worker.IsBackground = true;
        s_worker.Start();

        if (s_debug)
            Debug.Log("[ESP32] Start zoeken" + (s_lastGoodPort != "" ? " (eerst " + s_lastGoodPort + ")" : "") + "...");
    }

    static void StopConnection()
    {
        s_running = false;
        s_connected = false;

        SerialPort[] toClose;
        lock (s_openPorts) toClose = s_openPorts.ToArray();
        foreach (SerialPort p in toClose)
        {
            try { p.Close(); }
            catch { }
        }

        if (s_worker != null && s_worker.IsAlive)
            s_worker.Join(2000);

        s_worker = null;
    }

    static void ConnectionLoop()
    {
        string lastSummary = null;
        int round = 0;

        while (s_running)
        {
            string[] ports;
            try { ports = SerialPort.GetPortNames(); }
            catch { ports = new string[0]; }

            // Unieke poorten; eerst de ingestelde, dan de laatst werkende.
            List<string> portList = new List<string>();
            foreach (string pName in new[] { s_preferredPort, s_lastGoodPort })
                if (!string.IsNullOrEmpty(pName) && Array.IndexOf(ports, pName) >= 0 && !portList.Contains(pName))
                    portList.Add(pName);
            foreach (string pName in ports)
                if (!portList.Contains(pName))
                    portList.Add(pName);

            if (portList.Count == 0)
            {
                LogOnce(ref lastSummary, "[ESP32] Geen COM-poorten gevonden. Zit de USB-kabel erin?");
                SleepWhileRunning(500);
                continue;
            }

            // Rondes: snel (zonder reset), reset met DTR/RTS standaard, snel, reset met DTR/RTS andersom.
            int mode = round % 4;
            round++;
            bool quick = mode == 0 || mode == 2;
            bool dtr = quick ? false : (mode == 1 ? s_dtrDefault : !s_dtrDefault);

            // Alle poorten tegelijk testen.
            int n = portList.Count;
            SerialPort[] found = new SerialPort[n];
            string[] reasons = new string[n];
            Thread[] probes = new Thread[n];

            for (int i = 0; i < n; i++)
            {
                int idx = i;
                probes[i] = new Thread(() => found[idx] = Probe(portList[idx], quick, dtr, out reasons[idx]));
                probes[i].IsBackground = true;
                probes[i].Start();
            }
            foreach (Thread t in probes)
                t.Join();

            int winner = -1;
            for (int i = 0; i < n; i++)
            {
                if (found[i] == null)
                    continue;
                if (winner < 0)
                    winner = i;
                else
                    ClosePort(found[i]);
            }

            if (winner < 0)
            {
                if (!quick)
                {
                    List<string> parts = new List<string>();
                    for (int i = 0; i < n; i++)
                        parts.Add(portList[i] + ": " + reasons[i]);
                    LogOnce(ref lastSummary, "[ESP32] Geen ESP32 gevonden (" + string.Join(" | ", parts) +
                                             "). Blijft automatisch zoeken...");
                }
                SleepWhileRunning((int)(s_retryInterval * 1000));
                continue;
            }

            SerialPort sp = found[winner];
            string port = portList[winner];
            lastSummary = null;
            s_lastGoodPort = port;
            s_currentPort = port;
            s_connected = true;
            round = 0;

            if (s_debug)
                Debug.Log("[ESP32] Verbonden met " + port + (quick ? " (snel, zonder reset)" : " (na reset, DTR/RTS " + (dtr ? "aan" : "uit") + ")"));

            try { ReadLoop(sp); }
            catch (Exception e)
            {
                if (s_debug)
                    Debug.LogWarning("[ESP32] Verbinding verloren: " + e.Message);
            }

            s_connected = false;
            s_currentPort = "";
            ClosePort(sp);
        }
    }

    // Opent een poort en kijkt of de ESP32 erachter zit. Geeft de open poort terug, of null.
    // quick = true: ESP32 niet resetten en niet wachten op opstarten.
    static SerialPort Probe(string port, bool quick, bool dtr, out string reason)
    {
        SerialPort sp = null;
        try
        {
            sp = new SerialPort(port, 115200, Parity.None, 8, StopBits.One);
            sp.ReadTimeout = 100;
            sp.WriteTimeout = 200;
            sp.NewLine = "\n";
            sp.DtrEnable = dtr;
            sp.RtsEnable = dtr;

            lock (s_openPorts) s_openPorts.Add(sp);
            sp.Open();

            if (!quick)
            {
                SleepWhileRunning((int)(s_bootWait * 1000));
                if (!s_running)
                {
                    reason = "gestopt";
                    ClosePort(sp);
                    return null;
                }
                sp.DiscardInBuffer();
            }

            float timeout = quick ? s_quickTimeout : s_handshakeTimeout;
            int needed = quick ? 2 : 3;
            int dataLines = 0;
            string lastLine = null;
            DateTime start = DateTime.UtcNow;
            DateTime lastHello = DateTime.MinValue;

            while (s_running && (DateTime.UtcNow - start).TotalSeconds < timeout)
            {
                if ((DateTime.UtcNow - lastHello).TotalSeconds >= 0.5)
                {
                    try { sp.WriteLine("HELLO"); } catch (TimeoutException) { }
                    lastHello = DateTime.UtcNow;
                }

                try
                {
                    string line = sp.ReadLine().Trim();
                    if (line.Length == 0)
                        continue;

                    lastLine = line;

                    if (line == "ESP32_CONTROLLER" ||
                        (ParseSensorData(line, out _, out _, out _, out _) && ++dataLines >= needed))
                    {
                        reason = "ok";
                        return sp;
                    }
                }
                catch (TimeoutException) { }
            }

            reason = lastLine == null
                ? "stuurt niets"
                : "geen ESP32 (\"" + (lastLine.Length > 30 ? lastLine.Substring(0, 30) : lastLine) + "\")";
        }
        catch (UnauthorizedAccessException)
        {
            reason = "bezet door ander programma (Serial Monitor dicht?)";
        }
        catch (Exception e)
        {
            string m = e.Message.ToLowerInvariant();
            reason = (m.Contains("geweigerd") || m.Contains("denied") || m.Contains("access"))
                ? "BEZET door ander programma (Arduino Serial Monitor / tweede Unity / game-exe?)"
                : e.Message;
        }

        ClosePort(sp);
        return null;
    }

    static void ClosePort(SerialPort sp)
    {
        if (sp == null)
            return;

        lock (s_openPorts) s_openPorts.Remove(sp);

        try
        {
            if (sp.IsOpen)
                sp.Close();
            sp.Dispose();
        }
        catch { }
    }

    // Logt alleen als de melding anders is dan de vorige, zodat de console niet volloopt.
    static void LogOnce(ref string last, string msg)
    {
        if (msg == last)
            return;
        last = msg;
        if (s_debug)
            Debug.LogWarning(msg);
    }

    static void SleepWhileRunning(int ms)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (s_running && DateTime.UtcNow < end)
            Thread.Sleep(20);
    }

    static void ReadLoop(SerialPort port)
    {
        port.ReadTimeout = 300;
        DateTime lastData = DateTime.UtcNow;

        while (s_running && port.IsOpen)
        {
            if ((DateTime.UtcNow - lastData).TotalSeconds > s_dataTimeout)
            {
                if (s_debug)
                    Debug.LogWarning("[ESP32] " + s_dataTimeout + "s geen data van " + s_currentPort + ", opnieuw zoeken...");
                break;
            }

            try
            {
                string line = port.ReadLine().Trim();

                if (ParseSensorData(line, out float height, out float rollL, out float rollR, out int button))
                {
                    lastData = DateTime.UtcNow;

                    lock (s_dataLock)
                    {
                        if (height >= 0) { s_height = height; s_hasHeight = true; }
                        if (rollL >= 0) { s_rollL = rollL; s_hasRollL = true; }
                        if (rollR >= 0) { s_rollR = rollR; s_hasRollR = true; }

                        s_button = button == 1;
                        s_hasButton = true;
                    }
                }
            }
            catch (TimeoutException)
            {
                // Wachten op nieuwe data.
            }
            catch (Exception e)
            {
                if (s_debug)
                    Debug.LogWarning("[ESP32] Verbinding verloren: " + e.Message);

                break;
            }
        }
    }

    // Formaat:
    // hoogte,rollLinks,rollRechts,knop
    static bool ParseSensorData(string line, out float height, out float rollL, out float rollR, out int button)
    {
        height = -1;
        rollL = -1;
        rollR = -1;
        button = 0;

        string[] parts = line.Split(',');

        if (parts.Length < 4)
            return false;

        bool validHeight = float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out height);
        bool validRollL = float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rollL);
        bool validRollR = float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rollR);
        bool validButton = int.TryParse(parts[3].Trim(), out button);

        return validHeight && validRollL && validRollR && validButton && (button == 0 || button == 1);
    }

    // ------------------------------------------------------------ per scene

    void Awake()
    {
        ApplySettings();

        // Meteen de laatste waardes overnemen, zodat er geen sprong vanaf 0 is na een scenewissel.
        PullData();
        usbValue = targetValue;
        usbValue2 = targetValue2;
        usbValue3 = targetValue3;
    }

    void OnEnable()
    {
        // Bv. na het stoppen van de verbinding: opnieuw beginnen.
        StartConnection();
    }

    void OnValidate()
    {
        if (Application.isPlaying)
            ApplySettings();
    }

    void ApplySettings()
    {
        s_preferredPort = preferredPort ?? "";
        s_retryInterval = retryDelay;
        s_quickTimeout = quickProbeTimeout;
        s_bootWait = bootWaitSeconds;
        s_handshakeTimeout = handshakeTimeout;
        s_dataTimeout = dataTimeout;
        s_dtrDefault = enableDtrRts;
        s_debug = debugLogs;
    }

    void PullData()
    {
        lock (s_dataLock)
        {
            HasHeight = s_hasHeight;
            HasRollLeft = s_hasRollL;
            HasRollRight = s_hasRollR;
            HasButton = s_hasButton;

            if (s_hasHeight) targetValue = s_height;
            if (s_hasRollL) targetValue2 = s_rollL;
            if (s_hasRollR) targetValue3 = s_rollR;
            if (s_hasButton) buttonPressed = s_button;
        }
    }

    void Update()
    {
        PullData();

        // Werkende poort onthouden voor de volgende keer dat de game start.
        if (s_connected && s_lastGoodPort != s_savedPort)
        {
            s_savedPort = s_lastGoodPort;
            PlayerPrefs.SetString(PrefsPortKey, s_savedPort);
            PlayerPrefs.Save();
        }

        float t = 1f - Mathf.Exp(-smoothSpeed * Time.deltaTime);

        usbValue = Mathf.Lerp(usbValue, targetValue, t);
        usbValue2 = Mathf.Lerp(usbValue2, targetValue2, t);
        usbValue3 = Mathf.Lerp(usbValue3, targetValue3, t);
    }

    // Let op: bij een scenewissel blijft de verbinding open (geen StopConnection in OnDestroy).
    // De verbinding stopt pas als de game (of Play mode) stopt.
}
