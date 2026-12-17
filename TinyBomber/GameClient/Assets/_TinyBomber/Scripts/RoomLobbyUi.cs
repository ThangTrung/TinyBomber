using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public sealed class RoomLobbyUi : MonoBehaviour
{
    private const string DefaultConnectionPrompt = "Nhập địa chỉ server.";
    private static readonly Color32 InfoColor = new Color32(0x3B, 0x2A, 0x1E, 0xFF);
    private static readonly Color32 ProgressColor = new Color32(0x8A, 0x52, 0x00, 0xFF);
    private static readonly Color32 ErrorColor = new Color32(0xB0, 0x1C, 0x1C, 0xFF);
    private static readonly Color32 WarningColor = new Color32(0x9A, 0x48, 0x00, 0xFF);

    [Header("Backdrop")]
    [SerializeField] private GameObject overlayBackdrop;

    [Header("Connect Panel")]
    [SerializeField] private GameObject connectPanel;
    [SerializeField] private TMP_InputField addressInput;
    [SerializeField] private Button connectButton;
    [SerializeField] private TMP_Text connectStatusText;

    [Header("Lobby Panel")]
    [SerializeField] private GameObject lobbyPanel;
    [SerializeField] private TMP_Text lobbyInfoText;
    [SerializeField] private Button createButton;
    [SerializeField] private TMP_InputField roomCodeInput;
    [SerializeField] private Button joinButton;
    [SerializeField] private TMP_Text lobbyStatusText;
    [SerializeField] private Button changeServerButton;

    private Client client;
    private Action onCreate;
    private Action<string> onJoin;
    private Action onLeave;
    private bool initialized;
    private string lastConnectAddress;

    // Temporary M9.B2 room controls until the in-room panel replaces DefaultControls.
    private GameObject roomControls;
    private Button leaveButton;
    private Text roomCode;

    public void Initialize(Transform canvas, Client targetClient, Action create, Action<string> join, Action leave)
    {
        if (initialized) return;
        initialized = true;

        client = targetClient;
        onCreate = create;
        onJoin = join;
        onLeave = leave;

        if (addressInput)
        {
            addressInput.characterLimit = 253;
            addressInput.text = client ? client.ip : string.Empty;
        }
        if (roomCodeInput)
        {
            roomCodeInput.contentType = TMP_InputField.ContentType.Custom;
            roomCodeInput.characterValidation = TMP_InputField.CharacterValidation.Digit;
            roomCodeInput.characterLimit = 10;
        }

        if (connectButton) connectButton.onClick.AddListener(HandleConnectClicked);
        if (createButton) createButton.onClick.AddListener(HandleCreateClicked);
        if (joinButton) joinButton.onClick.AddListener(HandleJoinClicked);
        if (changeServerButton) changeServerButton.onClick.AddListener(HandleChangeServerClicked);

        if (canvas) CreateTemporaryRoomControls(canvas);
    }

    public void Refresh(bool connected, int roomId, bool requestPending, bool connecting, int playerId,
        string connectionStatus, string roomError, string udpHealthWarning)
    {
        bool inRoom = roomId > 0;
        bool showConnect = !connected;
        bool showLobby = connected && !inRoom;

        if (overlayBackdrop) overlayBackdrop.SetActive(showConnect || showLobby);
        if (connectPanel) connectPanel.SetActive(showConnect);
        if (lobbyPanel) lobbyPanel.SetActive(showLobby);

        if (addressInput) addressInput.interactable = !connecting;
        if (connectButton) connectButton.interactable = !connecting;
        if (connectStatusText)
        {
            string status = string.IsNullOrEmpty(connectionStatus) ? DefaultConnectionPrompt : connectionStatus;
            connectStatusText.text = status;
            connectStatusText.color = connecting
                ? ProgressColor
                : status == DefaultConnectionPrompt ? InfoColor : ErrorColor;
        }

        bool lobbyInteractive = !requestPending;
        if (lobbyInfoText)
        {
            string serverAddress = !string.IsNullOrEmpty(lastConnectAddress)
                ? lastConnectAddress
                : (client ? client.ip : string.Empty);
            lobbyInfoText.text = $"Mã người chơi: P{playerId}  •  Máy chủ: {serverAddress}";
        }
        if (createButton) createButton.interactable = lobbyInteractive;
        if (changeServerButton) changeServerButton.interactable = lobbyInteractive;
        if (joinButton) joinButton.interactable = lobbyInteractive;
        if (roomCodeInput) roomCodeInput.interactable = lobbyInteractive;
        if (lobbyStatusText)
        {
            if (requestPending)
            {
                lobbyStatusText.text = "Đang vào phòng…";
                lobbyStatusText.color = ProgressColor;
            }
            else if (!string.IsNullOrEmpty(roomError))
            {
                lobbyStatusText.text = string.IsNullOrEmpty(udpHealthWarning)
                    ? roomError
                    : $"{roomError}\n{udpHealthWarning}";
                lobbyStatusText.color = ErrorColor;
            }
            else if (!string.IsNullOrEmpty(udpHealthWarning))
            {
                lobbyStatusText.text = udpHealthWarning;
                lobbyStatusText.color = WarningColor;
            }
            else
            {
                lobbyStatusText.text = string.Empty;
                lobbyStatusText.color = InfoColor;
            }
        }

        if (roomControls) roomControls.SetActive(connected && inRoom);
        if (leaveButton) leaveButton.interactable = !requestPending;
        if (roomCode) roomCode.text = $"Mã phòng: {roomId}";
    }

    private void OnDestroy()
    {
        if (connectButton) connectButton.onClick.RemoveListener(HandleConnectClicked);
        if (createButton) createButton.onClick.RemoveListener(HandleCreateClicked);
        if (joinButton) joinButton.onClick.RemoveListener(HandleJoinClicked);
        if (changeServerButton) changeServerButton.onClick.RemoveListener(HandleChangeServerClicked);
        if (leaveButton) leaveButton.onClick.RemoveListener(HandleLeaveClicked);
        if (roomControls) Destroy(roomControls);
    }

    private void HandleConnectClicked()
    {
        if (!client) return;
        string address = addressInput ? addressInput.text.Trim() : string.Empty;
        lastConnectAddress = address;
        client.ConnectToServer(address);
    }

    private void HandleCreateClicked() => onCreate?.Invoke();

    private void HandleJoinClicked() => onJoin?.Invoke(roomCodeInput ? roomCodeInput.text : string.Empty);

    private void HandleChangeServerClicked()
    {
        if (client) client.ReturnToServerSelection();
    }

    private void HandleLeaveClicked() => onLeave?.Invoke();

    private void CreateTemporaryRoomControls(Transform canvas)
    {
        roomControls = new GameObject("Room Controls", typeof(RectTransform));
        Place(roomControls, canvas, 16, -68, 320, 90);
        leaveButton = AddButton("Rời phòng", roomControls.transform, 172, 0, 128);
        leaveButton.onClick.AddListener(HandleLeaveClicked);

        var label = DefaultControls.CreateText(default);
        label.name = "Room Code";
        Place(label, roomControls.transform, 0, -48, 320, 36);
        roomCode = label.GetComponent<Text>();
        roomCode.color = Color.white;
        roomCode.fontSize = 20;
        roomCode.alignment = TextAnchor.MiddleLeft;
        roomCode.raycastTarget = false;
    }

    private static Button AddButton(string caption, Transform parent, float x, float y, float width)
    {
        var control = DefaultControls.CreateButton(default);
        control.name = caption;
        Place(control, parent, x, y, width, 40);
        var label = control.GetComponentInChildren<Text>();
        label.text = caption;
        label.fontSize = 18;
        return control.GetComponent<Button>();
    }

    private static void Place(GameObject control, Transform parent, float x, float y, float width, float height)
    {
        var rect = (RectTransform)control.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(x, y);
        rect.sizeDelta = new Vector2(width, height);
    }
}
