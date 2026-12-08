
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
    public float bootWaitSeconds = 2f;

    [Header("Debug")]
    public bool debugLogs = true;

    private SerialPort serialPort;
    private Thread worker;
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
        worker = new Thread(ConnectionLoop);
        worker.IsBackground = true;
        worker.Start();
    }

    void ConnectionLoop()
    {
        while (running)
        {
            string[] ports;

            try
            {
                ports = SerialPort.GetPortNames();
            }
            catch
            {
                Thread.Sleep(1000);
                continue;
            }

            List<string> portList = new List<string>(ports);

            if (!string.IsNullOrEmpty(preferredPort))
            {
                portList.Remove(preferredPort);
                portList.Insert(0, preferredPort);
            }

            foreach (string port in portList)
            {
                if (!running)
                    break;

                SerialPort candidate = null;

                try
                {
                    if (debugLogs)
                        Debug.Log("[ESP32] Probeer " + port);

                    candidate = new SerialPort(
                        port,
                        115200,
                        Parity.None,
                        8,
                        StopBits.One
                    );

                    candidate.ReadTimeout = 500;
                    candidate.WriteTimeout = 500;
                    candidate.NewLine = "\n";
                    candidate.DtrEnable = false;
                    candidate.RtsEnable = false;

                    candidate.Open();

                    Thread.Sleep((int)(bootWaitSeconds * 1000));

                    candidate.DiscardInBuffer();

                    // Handshake met ESP32
                    candidate.WriteLine("HELLO");

                    bool handshakeValid = false;
                    DateTime handshakeStart = DateTime.UtcNow;

                    while (running &&
                           (DateTime.UtcNow - handshakeStart).TotalSeconds < 5)
                    {
                        try
                        {
                            string response = candidate.ReadLine().Trim();

                            if (response == "ESP32_CONTROLLER")
                            {
                                handshakeValid = true;
                                break;
                            }
                        }
                        catch (TimeoutException) { }
                    }

                    if (!handshakeValid)
                        continue;

                    serialPort = candidate;
                    currentPort = port;
                    connected = true;

                    if (debugLogs)
                        Debug.Log("[ESP32] Verbonden: " + port);

                    ReadLoop(candidate);

                    connected = false;
                    serialPort = null;
                    currentPort = "";
                }
                catch (Exception e)
                {
                    if (debugLogs)
                        Debug.LogWarning("[ESP32] " + port + ": " + e.Message);
                }
                finally
                {
                    if (candidate != null)
                    {
                        try
                        {
                            if (candidate.IsOpen)
                                candidate.Close();

                            candidate.Dispose();
                        }
                        catch { }
                    }
                }
            }

            if (running && !connected)
                Thread.Sleep((int)(retryInterval * 1000));
        }
    }

    void ReadLoop(SerialPort port)
    {
        if (debugLogs)
            Debug.Log("[ESP32] Sensorverbinding actief!");

        while (running && port.IsOpen)
        {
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

        if (serialPort != null)
        {
            try
            {
                serialPort.Close();
            }
            catch { }
        }

        if (worker != null && worker.IsAlive)
        {
            worker.Join(1000);
            worker = null;
        }
    }
}
