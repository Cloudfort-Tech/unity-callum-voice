using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Callum;

/// <summary>
/// Complete UI controller for the Callem voice chat.
/// Manages connection panel, room view, participants, and log.
/// </summary>
public class VoiceChatUI : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private CallemBehaviour callem;

    [Header("Connection Panel")]
    [SerializeField] private GameObject connectPanel;
    [SerializeField] private TMP_InputField serverInput;
    [SerializeField] private TMP_InputField peerInput;
    [SerializeField] private TMP_InputField apiKeyInput;
    [SerializeField] private Button connectBtn;
    [SerializeField] private TextMeshProUGUI connectBtnText;

    [Header("Room Panel")]
    [SerializeField] private GameObject roomPanel;
    [SerializeField] private TMP_InputField roomInput;
    [SerializeField] private Button joinBtn;
    [SerializeField] private Image statusDot;
    [SerializeField] private TextMeshProUGUI statusText;

    [Header("Room View")]
    [SerializeField] private GameObject roomView;
    [SerializeField] private TextMeshProUGUI roomTitle;
    [SerializeField] private TextMeshProUGUI peerCountText;
    [SerializeField] private Transform participantsParent;
    [SerializeField] private GameObject participantPrefab;
    [SerializeField] private Button micBtn;
    [SerializeField] private Button leaveBtn;
    [SerializeField] private Button disconnectBtn;

    [Header("Log")]
    [SerializeField] private ScrollRect logScroll;
    [SerializeField] private TextMeshProUGUI logText;

    // Colors
    private static readonly Color BgColor = new Color(0.06f, 0.06f, 0.10f);
    private static readonly Color SurfaceColor = new Color(0.10f, 0.10f, 0.18f);
    private static readonly Color Surface2Color = new Color(0.15f, 0.15f, 0.25f);
    private static readonly Color BorderColor = new Color(0.18f, 0.18f, 0.29f);
    private static readonly Color TextColor = new Color(0.88f, 0.88f, 0.88f);
    private static readonly Color TextDimColor = new Color(0.53f, 0.53f, 0.67f);
    private static readonly Color PrimaryColor = new Color(0.49f, 0.23f, 0.93f);
    private static readonly Color SuccessColor = new Color(0.06f, 0.73f, 0.51f);
    private static readonly Color DangerColor = new Color(0.94f, 0.27f, 0.27f);

    private readonly Dictionary<string, GameObject> _participantObjects = new Dictionary<string, GameObject>();

    private void Start()
    {
        if (callem == null)
            callem = FindObjectOfType<CallemBehaviour>();

        if (callem != null)
        {
            callem.OnConnected.AddListener(OnConnected);
            callem.OnDisconnected.AddListener(OnDisconnected);
            callem.OnPeerJoined.AddListener(OnPeerJoined);
            callem.OnPeerLeft.AddListener(OnPeerLeft);
            callem.OnAudioReceived.AddListener(OnAudioReceived);
            callem.OnError.AddListener(OnError);
        }

        // Wire buttons
        connectBtn.onClick.AddListener(OnConnectClicked);
        joinBtn.onClick.AddListener(OnJoinClicked);
        micBtn.onClick.AddListener(OnMicToggled);
        leaveBtn.onClick.AddListener(OnLeaveClicked);
        disconnectBtn.onClick.AddListener(OnDisconnectClicked);

        // Initial state
        ShowConnectPanel();
        Log("Voice Chat ready", "info");
    }

    // ── Panel visibility ────────────────────────────────────────

    private void ShowConnectPanel()
    {
        connectPanel.SetActive(true);
        roomPanel.SetActive(false);
        roomView.SetActive(false);
        connectBtn.interactable = true;
        connectBtnText.text = "Connect";
    }

    private void ShowRoomPanel()
    {
        connectPanel.SetActive(false);
        roomPanel.SetActive(true);
        roomView.SetActive(false);
    }

    private void ShowRoomView()
    {
        connectPanel.SetActive(false);
        roomPanel.SetActive(false);
        roomView.SetActive(true);
        roomTitle.text = $"Room: {callem.CurrentRoom}";
    }

    // ── Button handlers ─────────────────────────────────────────

    private void OnConnectClicked()
    {
        string addr = serverInput.text.Trim();
        string pid = peerInput.text.Trim();
        string apiKey = apiKeyInput != null ? apiKeyInput.text.Trim() : "";

        if (string.IsNullOrEmpty(addr))
        {
            Log("Enter a server address", "err");
            return;
        }

        if (string.IsNullOrEmpty(pid))
            pid = "user-" + Random.Range(1000, 9999).ToString();

        callem.SetServerAddress(addr);
        callem.SetPeerId(pid);
        if (!string.IsNullOrEmpty(apiKey))
            callem.SetApiKey(apiKey);
        peerInput.text = pid;

        connectBtn.interactable = false;
        connectBtnText.text = "Connecting...";
        Log($"Connecting to {addr}...");

        callem.Connect();
    }

    private void OnJoinClicked()
    {
        string rid = roomInput.text.Trim();
        if (string.IsNullOrEmpty(rid))
        {
            Log("Enter a room ID", "err");
            return;
        }

        callem.JoinRoom(rid);
        ShowRoomView();
        Log($"Joined room \"{rid}\"", "ok");
    }

    private void OnMicToggled()
    {
        if (callem.IsRecording)
        {
            callem.StopMicrophone();
            Log("Microphone off");
        }
        else
        {
            callem.StartMicrophone();
            Log("Microphone on", "ok");
        }
    }

    private void OnLeaveClicked()
    {
        callem.StopMicrophone();
        callem.LeaveRoom();
        ClearParticipants();
        ShowRoomPanel();
        Log("Left room");
    }

    private void OnDisconnectClicked()
    {
        callem.StopMicrophone();
        callem.Disconnect();
        ClearParticipants();
        ShowConnectPanel();
        Log("Disconnected");
    }

    // ── Callem event handlers ───────────────────────────────────

    private void OnConnected()
    {
        Log("Connected!", "ok");
        connectBtn.interactable = true;
        connectBtnText.text = "Connect";
        statusDot.color = SuccessColor;
        statusText.text = "Connected";
        ShowRoomPanel();
    }

    private void OnDisconnected(string reason)
    {
        Log($"Disconnected: {reason}");
        statusDot.color = TextDimColor;
        statusText.text = "Disconnected";
        ClearParticipants();
        ShowConnectPanel();
    }

    private void OnPeerJoined(string peerId)
    {
        Log($"Peer joined: {peerId}", "ok");
        UpdatePeerCount();
        AddParticipant(peerId);
    }

    private void OnPeerLeft(string peerId)
    {
        Log($"Peer left: {peerId}");
        UpdatePeerCount();
        RemoveParticipant(peerId);
    }

    private void OnAudioReceived(string peerId, byte[] pcm16)
    {
        // Audio playback is handled by CallemExample or custom code
        // Here we just update the speaking indicator
        float rms = CallemAudioHelper.ComputeRmsPcm16(pcm16);
        if (rms > 0.012f)
            SetParticipantSpeaking(peerId, true);
    }

    private void OnError(string error)
    {
        Log($"Error: {error}", "err");
    }

    // ── Participant management ──────────────────────────────────

    private void AddParticipant(string peerId)
    {
        if (_participantObjects.ContainsKey(peerId)) return;

        GameObject obj;
        if (participantPrefab != null)
        {
            obj = Instantiate(participantPrefab, participantsParent);
        }
        else
        {
            obj = CreateParticipantUI(peerId);
        }

        obj.name = $"Participant_{peerId}";
        obj.SetActive(true);

        // Set name text
        var nameText = obj.GetComponentInChildren<TextMeshProUGUI>();
        if (nameText != null)
        {
            bool isSelf = peerId == callem.Client?.Config?.PeerId;
            nameText.text = isSelf ? $"{peerId} (you)" : peerId;
        }

        _participantObjects[peerId] = obj;
    }

    private void RemoveParticipant(string peerId)
    {
        if (_participantObjects.TryGetValue(peerId, out GameObject obj))
        {
            _participantObjects.Remove(peerId);
            Destroy(obj);
        }
    }

    private void ClearParticipants()
    {
        foreach (var kvp in _participantObjects)
        {
            if (kvp.Value != null) Destroy(kvp.Value);
        }
        _participantObjects.Clear();
    }

    private void SetParticipantSpeaking(string peerId, bool speaking)
    {
        if (_participantObjects.TryGetValue(peerId, out GameObject obj))
        {
            var img = obj.GetComponent<Image>();
            if (img != null)
            {
                img.color = speaking
                    ? new Color(PrimaryColor.r, PrimaryColor.g, PrimaryColor.b, 0.3f)
                    : Surface2Color;
            }
        }
    }

    private void UpdatePeerCount()
    {
        int count = callem.GetPeers().Count + 1; // +1 for self
        peerCountText.text = $"{count} peer{(count != 1 ? "s" : "")}";
    }

    // ── Logging ─────────────────────────────────────────────────

    public void Log(string msg, string type = "info")
    {
        if (logText == null) return;

        string time = System.DateTime.Now.ToString("HH:mm:ss");
        string color;
        switch (type)
        {
            case "ok": color = "#10b981"; break;
            case "err": color = "#ef4444"; break;
            default: color = "#8888aa"; break;
        }

        logText.text += $"<color={color}>[{time}] {msg}</color>\n";

        // Auto-scroll to bottom
        Canvas.ForceUpdateCanvases();
        if (logScroll != null)
            logScroll.verticalNormalizedPosition = 0f;
    }

    // ── Create participant UI element programmatically ──────────

    private GameObject CreateParticipantUI(string peerId)
    {
        // Root
        GameObject root = new GameObject($"Participant_{peerId}");
        root.transform.SetParent(participantsParent, false);

        var rootLayout = root.AddComponent<LayoutElement>();
        rootLayout.preferredWidth = 110;
        rootLayout.preferredHeight = 100;

        var rootImg = root.AddComponent<Image>();
        rootImg.color = Surface2Color;

        var rootVLayout = root.AddComponent<VerticalLayoutGroup>();
        rootVLayout.spacing = 6;
        rootVLayout.childAlignment = TextAnchor.MiddleCenter;
        rootVLayout.padding = new RectOffset(8, 8, 14, 8);
        rootVLayout.childForceExpandWidth = true;
        rootVLayout.childForceExpandHeight = false;

        // Avatar circle
        GameObject avatar = new GameObject("Avatar");
        avatar.transform.SetParent(root.transform, false);

        var avatarLayout = avatar.AddComponent<LayoutElement>();
        avatarLayout.preferredWidth = 48;
        avatarLayout.preferredHeight = 48;

        var avatarImg = avatar.AddComponent<Image>();
        avatarImg.color = new Color(0.2f, 0.2f, 0.35f);

        var avatarText = avatar.AddComponent<TextMeshProUGUI>();
        avatarText.alignment = TextAlignmentOptions.Center;
        avatarText.fontSize = 18;
        avatarText.fontStyle = FontStyles.Bold;
        avatarText.color = TextColor;
        string initials = peerId.Length >= 2 ? peerId.Substring(0, 2).ToUpper() : peerId.ToUpper();
        avatarText.text = initials;

        // Name
        GameObject nameObj = new GameObject("Name");
        nameObj.transform.SetParent(root.transform, false);

        var nameLayout = nameObj.AddComponent<LayoutElement>();
        nameLayout.preferredHeight = 20;

        var nameTmp = nameObj.AddComponent<TextMeshProUGUI>();
        nameTmp.alignment = TextAlignmentOptions.Center;
        nameTmp.fontSize = 12;
        nameTmp.color = TextDimColor;
        nameTmp.text = peerId;
        nameTmp.enableWordWrapping = false;
        nameTmp.overflowMode = TextOverflowModes.Ellipsis;

        return root;
    }
}
