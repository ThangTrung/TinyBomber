using System;
using GameShared;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public sealed class RoomLobbyUi : MonoBehaviour
{
    private const string DefaultConnectionPrompt = "Nhập địa chỉ server.";
    private static readonly Color32 PrimaryTextColor = new Color32(0x2B, 0x1D, 0x14, 0xFF);
    private static readonly Color32 InfoColor = new Color32(0x3B, 0x2A, 0x1E, 0xFF);
    private static readonly Color32 ProgressColor = new Color32(0x8A, 0x52, 0x00, 0xFF);
    private static readonly Color32 ErrorColor = new Color32(0xB0, 0x1C, 0x1C, 0xFF);
    private static readonly Color32 WarningColor = new Color32(0x9A, 0x48, 0x00, 0xFF);
    private static readonly Color32 WinColor = new Color32(0x1E, 0x7A, 0x34, 0xFF);
    private static readonly Color32 InGameProgressColor = new Color32(0xFF, 0xE0, 0x66, 0xFF);
    private static readonly Color32 InGameErrorColor = new Color32(0xFF, 0x6B, 0x6B, 0xFF);
    private static readonly Color32 InGameWarningColor = new Color32(0xFF, 0xD1, 0x66, 0xFF);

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

    [Header("Room Waiting Panel")]
    [SerializeField] private GameObject roomWaitingPanel;
    [SerializeField] private TMP_Text waitingTitleText;
    [SerializeField] private TMP_Text roomInfoText;
    [SerializeField] private TMP_Text readyStatusText;
    [SerializeField] private TMP_Text waitingFeedbackText;
    [SerializeField] private Button startButton;
    [SerializeField] private Button waitingLeaveButton;

    [Header("In-Game Room Bar")]
    [SerializeField] private GameObject inGameRoomBar;
    [SerializeField] private TMP_Text inGameRoomCodeText;
    [SerializeField] private Button inGameLeaveButton;
    [SerializeField] private TMP_Text inGameFeedbackText;

    [Header("Finished Overlay")]
    [SerializeField] private GameObject finishedOverlay;
    [SerializeField] private TMP_Text finishedTitleText;
    [SerializeField] private TMP_Text outcomeText;
    [SerializeField] private TMP_Text finishedInfoText;
    [SerializeField] private TMP_Text finishedFeedbackText;
    [SerializeField] private Button replayButton;
    [SerializeField] private Button finishedLeaveButton;

    private Client client;
    private Action onCreate;
    private Action<string> onJoin;
    private Action onLeave;
    private Action onStartOrReplay;
    private bool initialized;
    private string lastConnectAddress;

    public void Initialize(Client targetClient, Action create, Action<string> join, Action leave, Action startOrReplay)
    {
        if (initialized) return;
        initialized = true;

        client = targetClient;
        onCreate = create;
        onJoin = join;
        onLeave = leave;
        onStartOrReplay = startOrReplay;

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
        if (startButton) startButton.onClick.AddListener(HandleStartOrReplayClicked);
        if (waitingLeaveButton) waitingLeaveButton.onClick.AddListener(HandleLeaveClicked);
        if (inGameLeaveButton) inGameLeaveButton.onClick.AddListener(HandleLeaveClicked);
        if (replayButton) replayButton.onClick.AddListener(HandleStartOrReplayClicked);
        if (finishedLeaveButton) finishedLeaveButton.onClick.AddListener(HandleLeaveClicked);
    }

    public void Refresh(bool connected, int roomId, MatchPhase phase, bool hasRoster, int roundId,
        int readyCount, int winnerId, bool canRequestStart, bool requestPending, bool connecting,
        int playerId, string connectionStatus, string roomError, string udpHealthWarning)
    {
        bool inRoom = connected && roomId > 0;
        bool showConnect = !connected;
        bool showLobby = connected && !inRoom;
        bool showWaiting = inRoom && (phase == MatchPhase.Waiting || (phase == MatchPhase.Playing && !hasRoster));
        bool showInGame = inRoom && phase == MatchPhase.Playing && hasRoster;
        bool showFinished = inRoom && phase == MatchPhase.Finished;

        if (overlayBackdrop) overlayBackdrop.SetActive(showConnect || showLobby || showWaiting || showFinished);
        if (connectPanel) connectPanel.SetActive(showConnect);
        if (lobbyPanel) lobbyPanel.SetActive(showLobby);
        if (roomWaitingPanel) roomWaitingPanel.SetActive(showWaiting);
        if (inGameRoomBar) inGameRoomBar.SetActive(showInGame);
        if (finishedOverlay) finishedOverlay.SetActive(showFinished);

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
        ApplyFeedback(lobbyStatusText, requestPending, "Đang vào phòng…", roomError, udpHealthWarning,
            ProgressColor, ErrorColor, WarningColor, InfoColor);

        if (showWaiting)
        {
            bool waitingPhase = phase == MatchPhase.Waiting;
            if (waitingTitleText) waitingTitleText.text = waitingPhase ? "PHÒNG CHỜ" : "ĐANG DIỄN RA";
            if (roomInfoText) roomInfoText.text = $"Mã phòng: {roomId}  •  Người chơi: P{playerId}";
            if (readyStatusText)
            {
                readyStatusText.text = waitingPhase
                    ? (readyCount < 2
                        ? $"Sẵn sàng: {readyCount}/{Constants.MAX_PLAYERS}\nCần ít nhất 2 người để bắt đầu"
                        : $"Sẵn sàng: {readyCount}/{Constants.MAX_PLAYERS}")
                    : "Trận đấu đang diễn ra — Chờ ván sau…";
            }
            ApplyFeedback(waitingFeedbackText, requestPending, "Đang rời phòng…", roomError, udpHealthWarning,
                ProgressColor, ErrorColor, WarningColor, InfoColor);
            if (startButton)
            {
                startButton.gameObject.SetActive(waitingPhase);
                startButton.interactable = canRequestStart;
            }
            if (waitingLeaveButton) waitingLeaveButton.interactable = !requestPending;
        }

        if (showInGame)
        {
            if (inGameRoomCodeText) inGameRoomCodeText.text = $"Phòng #{roomId}";
            if (inGameLeaveButton) inGameLeaveButton.interactable = !requestPending;
            ApplyFeedback(inGameFeedbackText, requestPending, "Đang rời phòng…", roomError, udpHealthWarning,
                InGameProgressColor, InGameErrorColor, InGameWarningColor, InGameProgressColor);
        }

        if (showFinished)
        {
            if (finishedTitleText) finishedTitleText.text = $"KẾT THÚC VÁN {roundId}";
            if (outcomeText)
            {
                if (winnerId == 0)
                {
                    outcomeText.text = "Hòa!";
                    outcomeText.color = InfoColor;
                }
                else if (hasRoster && winnerId == playerId)
                {
                    outcomeText.text = "Bạn thắng!";
                    outcomeText.color = WinColor;
                }
                else
                {
                    outcomeText.text = $"P{winnerId} thắng!";
                    outcomeText.color = PrimaryTextColor;
                }
            }
            if (finishedInfoText) finishedInfoText.text = $"Mã phòng: {roomId}  •  Sẵn sàng: {readyCount}/{Constants.MAX_PLAYERS}";
            ApplyFeedback(finishedFeedbackText, requestPending, "Đang rời phòng…", roomError, udpHealthWarning,
                ProgressColor, ErrorColor, WarningColor, InfoColor);
            if (replayButton) replayButton.interactable = canRequestStart;
            if (finishedLeaveButton) finishedLeaveButton.interactable = !requestPending;
        }
    }

    private void OnDestroy()
    {
        if (connectButton) connectButton.onClick.RemoveListener(HandleConnectClicked);
        if (createButton) createButton.onClick.RemoveListener(HandleCreateClicked);
        if (joinButton) joinButton.onClick.RemoveListener(HandleJoinClicked);
        if (changeServerButton) changeServerButton.onClick.RemoveListener(HandleChangeServerClicked);
        if (startButton) startButton.onClick.RemoveListener(HandleStartOrReplayClicked);
        if (waitingLeaveButton) waitingLeaveButton.onClick.RemoveListener(HandleLeaveClicked);
        if (inGameLeaveButton) inGameLeaveButton.onClick.RemoveListener(HandleLeaveClicked);
        if (replayButton) replayButton.onClick.RemoveListener(HandleStartOrReplayClicked);
        if (finishedLeaveButton) finishedLeaveButton.onClick.RemoveListener(HandleLeaveClicked);
    }

    private static void ApplyFeedback(TMP_Text label, bool requestPending, string pendingText,
        string roomError, string udpHealthWarning, Color32 progressColor, Color32 errorColor,
        Color32 warningColor, Color32 idleColor)
    {
        if (!label) return;
        if (requestPending)
        {
            label.text = pendingText;
            label.color = progressColor;
        }
        else if (!string.IsNullOrEmpty(roomError))
        {
            label.text = string.IsNullOrEmpty(udpHealthWarning)
                ? roomError
                : $"{roomError}\n{udpHealthWarning}";
            label.color = errorColor;
        }
        else if (!string.IsNullOrEmpty(udpHealthWarning))
        {
            label.text = udpHealthWarning;
            label.color = warningColor;
        }
        else
        {
            label.text = string.Empty;
            label.color = idleColor;
        }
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

    private void HandleStartOrReplayClicked() => onStartOrReplay?.Invoke();
}
