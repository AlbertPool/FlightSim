
using UnityEngine;
using System;
using System.IO.Ports;
using System.Globalization;
using System.Threading;
using System.Collections.Generic;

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
    public float retryInterval = 3f;
    public string preferredPort = "";
    public float bootWaitSeconds = 1.5f;
    public float handshakeTimeout = 4f;
    [Tooltip("Geen geldige data binnen deze tijd = verbinding opnieuw opzetten.")]
    public float dataTimeout = 5f;

    [Tooltip("Startwaarde voor DTR/RTS. Het script probeert daarna automatisch ook de andere stand.")]
    public bool enableDtrRts = true;

    [Header("Debug")]
    public bool debugLogs = true;

    private volatile SerialPort serialPort;
    // Alle poorten die op dit moment open zijn (ook tijdens het zoeken),
    // zodat StopConnection ze altijd kan sluiten.
    private readonly List<SerialPort> openPorts = new List<SerialPort>();
    // Laatst werkende poort; wordt bij de volgende zoekronde eerst geprobeerd.
    private static string lastGoodPort = "";
    private Thread worker;

    // Worker van een vorige ESP32reader (bv. na het herladen van een scene).
    // Een nieuwe worker wacht tot deze klaar is, anders is de COM-poort
    // nog bezet en geeft Windows "Toegang geweigerd".
    private static Thread lastWorker;
    private volatile bool running;
    private volatile bool connected;

    private readonly object dataLock = new object();

    private float receivedHeight;
    private float receivedRollLeft;
    private float receivedRollRight;
    private bool receivedButtonState;

    public bool HasHeight { get; private set; }
    public bool HasRollLeft { get; private set; }
    public bool HasRollRight { get; private set; }
    public bool HasRoll => HasRollLeft || HasRollRight;

    public bool HasReceivedValue => HasHeight || HasRoll;

    private string currentPort = "";

    public string StatusText =>
        connected ? "Verbonden met " + currentPort : "Zoekt naar ESP32...";

    void Start()
    {
        if (debugLogs)
            Debug.Log("[ESP32] Start zoeken...");

        StartConnection();
    }

    void StartConnection()
    {
        if (worker != null && worker.IsAlive)
            return;

        running = true;
        Thread previous = lastWorker;
        worker = new Thread(() =>
        {
            if (previous != null && previous.IsAlive)
                previous.Join(10000);
            ConnectionLoop();
        });
        lastWorker = worker;
        worker.IsBackground = true;
        worker.Start();
    }

    void ConnectionLoop()
    {
        string lastSummary = null;
        int round = 0;

        while (running)
        {
            string[] ports;
            try { ports = SerialPort.GetPortNames(); }
            catch { ports = new string[0]; }

            // Unieke poorten; eerst de ingestelde, dan de laatst werkende.
            List<string> portList = new List<string>();
            foreach (string pName in new[] { preferredPort, lastGoodPort })
                if (!string.IsNullOrEmpty(pName) && Array.IndexOf(ports, pName) >= 0 && !portList.Contains(pName))
                    portList.Add(pName);
            foreach (string pName in ports)
                if (!portList.Contains(pName))
                    portList.Add(pName);

            if (portList.Count == 0)
            {
                LogOnce(ref lastSummary, "[ESP32] Geen COM-poorten gevonden. Zit de USB-kabel erin?");
                SleepWhileRunning((int)(retryInterval * 1000));
                continue;
            }

            // DTR/RTS om en om proberen: sommige borden willen het aan, andere uit.
            bool dtr = (round % 2 == 0) ? enableDtrRts : !enableDtrRts;
            round++;

            // Alle poorten tegelijk testen.
            int n = portList.Count;
            SerialPort[] found = new SerialPort[n];
            string[] reasons = new string[n];
            Thread[] probes = new Thread[n];

            for (int i = 0; i < n; i++)
            {
                int idx = i;
                probes[i] = new Thread(() => found[idx] = Probe(portList[idx], dtr, out reasons[idx]));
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
                List<string> parts = new List<string>();
                for (int i = 0; i < n; i++)
                    parts.Add(portList[i] + ": " + reasons[i]);
                LogOnce(ref lastSummary, "[ESP32] Geen ESP32 gevonden (" + string.Join(" | ", parts) +
                                         "). Blijft automatisch zoeken...");
                SleepWhileRunning((int)(retryInterval * 1000));
                continue;
            }

            SerialPort sp = found[winner];
            string port = portList[winner];
            lastSummary = null;
            lastGoodPort = port;
            serialPort = sp;
            currentPort = port;
            connected = true;

            if (debugLogs)
                Debug.Log("[ESP32] Verbonden met " + port + " (DTR/RTS " + (dtr ? "aan" : "uit") + ")");

            try { ReadLoop(sp); }
            catch (Exception e)
            {
                if (debugLogs)
                    Debug.LogWarning("[ESP32] Verbinding verloren: " + e.Message);
            }

            connected = false;
            serialPort = null;
            currentPort = "";
            ClosePort(sp);
        }
    }

    // Opent een poort en kijkt of de ESP32 erachter zit. Geeft de open poort terug, of null.
    SerialPort Probe(string port, bool dtr, out string reason)
    {
        SerialPort sp = null;
        try
        {
            sp = new SerialPort(port, 115200, Parity.None, 8, StopBits.One);
            sp.ReadTimeout = 300;
            sp.WriteTimeout = 300;
            sp.NewLine = "\n";
            sp.DtrEnable = dtr;
            sp.RtsEnable = dtr;

            lock (openPorts) openPorts.Add(sp);
            sp.Open();

            SleepWhileRunning((int)(bootWaitSeconds * 1000));
            if (!running)
            {
                reason = "gestopt";
                ClosePort(sp);
                return null;
            }

            sp.DiscardInBuffer();

            int dataLines = 0;
            string lastLine = null;
            DateTime start = DateTime.UtcNow;
            DateTime lastHello = DateTime.MinValue;

            while (running && (DateTime.UtcNow - start).TotalSeconds < handshakeTimeout)
            {
                if ((DateTime.UtcNow - lastHello).TotalSeconds >= 1)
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
                        (ParseSensorData(line, out _, out _, out _, out _) && ++dataLines >= 3))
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

    void ClosePort(SerialPort sp)
    {
        if (sp == null)
            return;

        lock (openPorts) openPorts.Remove(sp);

        try
        {
            if (sp.IsOpen)
                sp.Close();
            sp.Dispose();
        }
        catch { }
    }

    // Logt alleen als de melding anders is dan de vorige, zodat de console niet volloopt.
    void LogOnce(ref string last, string msg)
    {
        if (msg == last)
            return;
        last = msg;
        if (debugLogs)
            Debug.LogWarning(msg);
    }

    void SleepWhileRunning(int ms)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (running && DateTime.UtcNow < end)
            Thread.Sleep(50);
    }

    void ReadLoop(SerialPort port)
    {
        DateTime lastData = DateTime.UtcNow;

        while (running && port.IsOpen)
        {
            if ((DateTime.UtcNow - lastData).TotalSeconds > dataTimeout)
            {
                if (debugLogs)
                    Debug.LogWarning("[ESP32] " + dataTimeout + "s geen data van " + currentPort + ", opnieuw zoeken...");
                break;
            }

            try
            {
                string line = port.ReadLine().Trim();

                if (ParseSensorData(
                    line,
                    out float height,
                    out float rollL,
                    out float rollR,
                    out int button))
                {
                    lastData = DateTime.UtcNow;

                    lock (dataLock)
                    {
                        if (height >= 0)
                        {
                            receivedHeight = height;
                            HasHeight = true;
                        }

                        if (rollL >= 0)
                        {
                            receivedRollLeft = rollL;
                            HasRollLeft = true;
                        }

                        if (rollR >= 0)
                        {
                            receivedRollRight = rollR;
                            HasRollRight = true;
                        }

                        receivedButtonState = button == 1;
                        HasButton = true;
                    }
                }
            }
            catch (TimeoutException)
            {
                // Wachten op nieuwe data.
            }
            catch (Exception e)
            {
                if (debugLogs)
                    Debug.LogWarning("[ESP32] Verbinding verloren: " + e.Message);

                break;
            }
        }
    }

    // Formaat:
    // hoogte,rollLinks,rollRechts,knop

    bool ParseSensorData(
        string line,
        out float height,
        out float rollL,
        out float rollR,
        out int button)
    {
        height = -1;
        rollL = -1;
        rollR = -1;
        button = 0;

        string[] parts = line.Split(',');

        if (parts.Length < 4)
            return false;

        bool validHeight = float.TryParse(
            parts[0].Trim(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out height
        );

        bool validRollL = float.TryParse(
            parts[1].Trim(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out rollL
        );

        bool validRollR = float.TryParse(
            parts[2].Trim(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out rollR
        );

        bool validButton = int.TryParse(
            parts[3].Trim(),
            out button
        );

        return validHeight &&
               validRollL &&
               validRollR &&
               validButton &&
               (button == 0 || button == 1);
    }

    void Update()
    {
        lock (dataLock)
        {
            if (HasHeight)
                targetValue = receivedHeight;

            if (HasRollLeft)
                targetValue2 = receivedRollLeft;

            if (HasRollRight)
                targetValue3 = receivedRollRight;

            if (HasButton)
                buttonPressed = receivedButtonState;
        }

        float t = 1f - Mathf.Exp(-smoothSpeed * Time.deltaTime);

        usbValue = Mathf.Lerp(usbValue, targetValue, t);
        usbValue2 = Mathf.Lerp(usbValue2, targetValue2, t);
        usbValue3 = Mathf.Lerp(usbValue3, targetValue3, t);
    }

    void OnDestroy()
    {
        StopConnection();
    }

    void OnApplicationQuit()
    {
        StopConnection();
    }

    void StopConnection()
    {
        running = false;

        SerialPort[] toClose;
        lock (openPorts) toClose = openPorts.ToArray();
        foreach (SerialPort p in toClose)
        {
            try { p.Close(); }
            catch { }
        }

        if (worker != null && worker.IsAlive)
            worker.Join(2000);

        worker = null;
    }
}