using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Callum;

public class GameController : MonoBehaviour
{
    [Header("Panels")]
    [SerializeField] private GameObject connectionPanel;
    [SerializeField] private GameObject lobbyPanel;
    [SerializeField] private GameObject roomPanel;

    [Header("Connection")]
    [SerializeField] private TMP_InputField nicknameInput;
    [SerializeField] private TMP_InputField serverURLInput;
    [SerializeField] private TMP_InputField voiceURLInput;
    [SerializeField] private TMP_InputField apiKeyInput;
    [SerializeField] private Button connectButton;
    [SerializeField] private TextMeshProUGUI connectBtnText;
    [SerializeField] private GameObject connectingIndicator;

    [Header("Lobby")]
    [SerializeField] private Transform roomListContent;
    [SerializeField] private TMP_InputField roomNameInput;
    [SerializeField] private TMP_InputField maxPlayersInput;
    [SerializeField] private Button createRoomButton;
    [SerializeField] private TMP_InputField joinCodeInput;
    [SerializeField] private Button joinByCodeButton;
    [SerializeField] private Button refreshButton;
    [SerializeField] private TextMeshProUGUI onlineCountText;

    [Header("Room")]
    [SerializeField] private TextMeshProUGUI roomNameText;
    [SerializeField] private TextMeshProUGUI roomCodeText;
    [SerializeField] private Button copyCodeButton;
    [SerializeField] private Transform playerListContent;
    [SerializeField] private TextMeshProUGUI voiceStatusText;
    [SerializeField] private Button connectVoiceButton;
    [SerializeField] private Button disconnectVoiceButton;
    [SerializeField] private Toggle muteToggle;
    [SerializeField] private Button leaveRoomButton;

    [Header("Toast")]
    [SerializeField] private Transform toastContainer;

    private CallemBehaviour _callem;
    private string _roomCode;
    private readonly Dictionary<string, GameObject> _playerObjects = new Dictionary<string, GameObject>();

    private void Start()
    {
        Screen.sleepTimeout = SleepTimeout.NeverSleep;

        _callem = FindObjectOfType<CallemBehaviour>();
        if (_callem == null) { Debug.LogError("No CallemBehaviour found!"); return; }

        _callem.OnConnected.AddListener(OnVoiceConnected);
        _callem.OnDisconnected.AddListener(OnVoiceDisconnected);
        _callem.OnPeerJoined.AddListener(OnPeerJoined);
        _callem.OnPeerLeft.AddListener(OnPeerLeft);
        _callem.OnError.AddListener(OnError);

        // Connection buttons
        connectButton.onClick.AddListener(OnConnectClicked);

        // Lobby buttons
        createRoomButton.onClick.AddListener(OnCreateRoomClicked);
        joinByCodeButton.onClick.AddListener(OnJoinByCodeClicked);
        if (refreshButton != null) refreshButton.onClick.AddListener(OnRefreshClicked);

        // Room buttons
        if (copyCodeButton != null) copyCodeButton.onClick.AddListener(OnCopyCodeClicked);
        connectVoiceButton.onClick.AddListener(OnConnectVoiceClicked);
        disconnectVoiceButton.onClick.AddListener(OnDisconnectVoiceClicked);
        leaveRoomButton.onClick.AddListener(OnLeaveRoomClicked);
        if (muteToggle != null) muteToggle.onValueChanged.AddListener(OnMuteToggled);

        ShowPanel(connectionPanel);
        if (connectingIndicator != null) connectingIndicator.SetActive(false);
    }

    // ── Panel management ──────────────────────────────────────

    private void ShowPanel(GameObject panel)
    {
        if (connectionPanel != null) connectionPanel.SetActive(panel == connectionPanel);
        if (lobbyPanel != null) lobbyPanel.SetActive(panel == lobbyPanel);
        if (roomPanel != null) roomPanel.SetActive(panel == roomPanel);
    }

    // ── Step 1: Connection ────────────────────────────────────

    private void OnConnectClicked()
    {
        string nick = nicknameInput.text.Trim();
        string voiceUrl = voiceURLInput != null ? voiceURLInput.text.Trim() : "";
        string apiKey = apiKeyInput != null ? apiKeyInput.text.Trim() : "";
        if (string.IsNullOrEmpty(nick)) nick = "user-" + Random.Range(1000, 9999);
        if (string.IsNullOrEmpty(voiceUrl)) voiceUrl = "callem.cloudfort.ir";

        _callem.SetPeerId(nick);
        _callem.SetServerAddress(voiceUrl);
        if (!string.IsNullOrEmpty(apiKey))
            _callem.SetApiKey(apiKey);

        connectButton.interactable = false;
        if (connectBtnText != null) connectBtnText.text = "Connecting...";
        if (connectingIndicator != null) connectingIndicator.SetActive(true);

        _callem.Connect();
    }

    private void OnVoiceConnected()
    {
        connectButton.interactable = true;
        if (connectBtnText != null) connectBtnText.text = "Connect";
        if (connectingIndicator != null) connectingIndicator.SetActive(false);
        if (voiceStatusText != null) voiceStatusText.text = "Connected";
        ShowPanel(lobbyPanel);
        Toast("Voice connected!");
    }

    private void OnVoiceDisconnected(string reason)
    {
        if (voiceStatusText != null) voiceStatusText.text = "Disconnected";
        ClearPlayers();
        ShowPanel(connectionPanel);
        connectButton.interactable = true;
        if (connectingIndicator != null) connectingIndicator.SetActive(false);
        Toast("Disconnected: " + reason);
    }

    // ── Step 2: Lobby ─────────────────────────────────────────

    private void OnCreateRoomClicked()
    {
        string roomName = roomNameInput != null ? roomNameInput.text.Trim() : "";
        if (string.IsNullOrEmpty(roomName)) roomName = "room-" + Random.Range(1000, 9999);

        _roomCode = Random.Range(100000, 999999).ToString();
        _callem.JoinRoom(roomName);

        if (roomNameText != null) roomNameText.text = roomName;
        if (roomCodeText != null) roomCodeText.text = "Code: " + _roomCode;
        ShowPanel(roomPanel);
        Toast("Created room: " + roomName);
    }

    private void OnJoinByCodeClicked()
    {
        string code = joinCodeInput != null ? joinCodeInput.text.Trim() : "";
        if (string.IsNullOrEmpty(code)) { Toast("Enter a room code"); return; }

        _roomCode = code;
        _callem.JoinRoom(code);
        if (roomNameText != null) roomNameText.text = "Room " + code;
        if (roomCodeText != null) roomCodeText.text = "Code: " + code;
        ShowPanel(roomPanel);
        Toast("Joined room");
    }

    private void OnRefreshClicked()
    {
        Toast("Refreshing room list...");
    }

    // ── Step 3: Room ──────────────────────────────────────────

    private void OnCopyCodeClicked()
    {
        if (!string.IsNullOrEmpty(_roomCode))
        {
            GUIUtility.systemCopyBuffer = _roomCode;
            Toast("Code copied!");
        }
    }

    private void OnConnectVoiceClicked()
    {
        _callem.StartMicrophone();
        if (voiceStatusText != null) voiceStatusText.text = "Speaking...";
        Toast("Microphone on");
    }

    private void OnDisconnectVoiceClicked()
    {
        _callem.StopMicrophone();
        if (voiceStatusText != null) voiceStatusText.text = "Muted";
        Toast("Microphone off");
    }

    private void OnMuteToggled(bool isMuted)
    {
        if (isMuted) _callem.StopMicrophone();
        else _callem.StartMicrophone();
    }

    private void OnLeaveRoomClicked()
    {
        _callem.StopMicrophone();
        _callem.LeaveRoom();
        ClearPlayers();
        ShowPanel(lobbyPanel);
        Toast("Left room");
    }

    // ── Peer events ───────────────────────────────────────────

    private void OnPeerJoined(string peerId)
    {
        AddPlayer(peerId);
        UpdatePlayerCount();
        Toast(peerId + " joined");
    }

    private void OnPeerLeft(string peerId)
    {
        RemovePlayer(peerId);
        UpdatePlayerCount();
        Toast(peerId + " left");
    }

    private void OnError(string error)
    {
        Toast("Error: " + error);
        Debug.LogError("[GameController] " + error);
    }

    // ── Player list ───────────────────────────────────────────

    private void AddPlayer(string peerId)
    {
        if (_playerObjects.ContainsKey(peerId) || playerListContent == null) return;
        var obj = CreatePlayerEntry(peerId);
        _playerObjects[peerId] = obj;
    }

    private void RemovePlayer(string peerId)
    {
        if (_playerObjects.TryGetValue(peerId, out GameObject obj))
        {
            _playerObjects.Remove(peerId);
            if (obj != null) Destroy(obj);
        }
    }

    private void ClearPlayers()
    {
        foreach (var kvp in _playerObjects)
            if (kvp.Value != null) Destroy(kvp.Value);
        _playerObjects.Clear();
    }

    private void UpdatePlayerCount()
    {
        int count = _callem.GetPeers().Count + 1;
        if (onlineCountText != null) onlineCountText.text = "Online: " + count;
    }

    private GameObject CreatePlayerEntry(string peerId)
    {
        var root = new GameObject("Player_" + peerId, typeof(RectTransform));
        root.transform.SetParent(playerListContent, false);
        var img = root.AddComponent<UnityEngine.UI.Image>();
        img.color = new Color(0.15f, 0.15f, 0.25f);
        var le = root.AddComponent<LayoutElement>();
        le.preferredHeight = 40;
        le.flexibleWidth = 1;
        var hlg = root.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(12, 12, 4, 4);
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.spacing = 8;

        var nameObj = new GameObject("Name", typeof(RectTransform));
        nameObj.transform.SetParent(root.transform, false);
        var tmp = nameObj.AddComponent<TextMeshProUGUI>();
        tmp.text = peerId;
        tmp.fontSize = 16;
        tmp.color = new Color(0.85f, 0.85f, 0.9f);
        var nle = nameObj.AddComponent<LayoutElement>();
        nle.flexibleWidth = 1;
        return root;
    }

    // ── Toast ─────────────────────────────────────────────────

    private void Toast(string msg)
    {
        Debug.Log("[Toast] " + msg);
        if (toastContainer == null) return;

        var toast = new GameObject("Toast", typeof(RectTransform));
        toast.transform.SetParent(toastContainer, false);
        var tle = toast.AddComponent<LayoutElement>();
        tle.preferredHeight = 30;
        tle.flexibleWidth = 1;
        var timg = toast.AddComponent<UnityEngine.UI.Image>();
        timg.color = new Color(0.2f, 0.2f, 0.35f, 0.9f);

        var msgObj = new GameObject("Msg", typeof(RectTransform));
        msgObj.transform.SetParent(toast.transform, false);
        var ttmp = msgObj.AddComponent<TextMeshProUGUI>();
        ttmp.text = msg;
        ttmp.fontSize = 14;
        ttmp.color = Color.white;
        ttmp.alignment = TextAlignmentOptions.MidlineLeft;
        var trt = msgObj.GetComponent<RectTransform>();
        trt.anchorMin = Vector2.zero;
        trt.anchorMax = Vector2.one;
        trt.offsetMin = new Vector2(10, 0);
        trt.offsetMax = new Vector2(-10, 0);

        Destroy(toast, 4f);
    }
}
