using System;
using System.Collections.Generic;
using GameShared;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class InGameHud : MonoBehaviour
{
    private const float EliminatedBrightness = 0.58f;
    private static readonly Color32 AliveStatusColor = new Color32(0x7C, 0xFF, 0x9B, 0xFF);
    private static readonly Color32 EliminatedStatusColor = new Color32(0xFF, 0x6B, 0x6B, 0xFF);

    [Serializable]
    public sealed class PlayerCardView
    {
        public GameObject root;
        public CanvasGroup canvasGroup;
        public TMP_Text playerNameText;
        public GameObject youBadge;
        public TMP_Text bombText;
        public TMP_Text statusText;
    }

    [SerializeField] private PlayerCardView[] cards = new PlayerCardView[Constants.MAX_PLAYERS];
    [SerializeField] private TMP_Text pingText;
    [SerializeField] private TMP_Text matchBannerText;

    private readonly Dictionary<int, int> playerToSlot = new Dictionary<int, int>(Constants.MAX_PLAYERS);
    private readonly Dictionary<PlayerCardView, (Graphic graphic, Color baseColor)[]> cardGraphics =
        new Dictionary<PlayerCardView, (Graphic graphic, Color baseColor)[]>(Constants.MAX_PLAYERS);
    private Client subscribedClient;

    private void OnEnable()
    {
        SyncPingSubscription();
    }

    private void OnDisable()
    {
        UnsubscribePing();
    }

    public void ShowRoster(IReadOnlyList<int> roster, Func<int, int> getSlot, int localPlayerId,
        Func<int, int> getBombCapacity)
    {
        playerToSlot.Clear();
        for (int i = 0; i < cards.Length; i++)
            if (cards[i]?.root) cards[i].root.SetActive(false);

        if (roster == null || roster.Count == 0)
        {
            Hide();
            return;
        }

        for (int i = 0; i < roster.Count; i++)
        {
            int playerId = roster[i];
            int slot = getSlot != null ? getSlot(playerId) : i;
            if ((uint)slot >= (uint)cards.Length || cards[slot] == null) continue;

            playerToSlot[playerId] = slot;
            PlayerCardView card = cards[slot];
            if (card.root) card.root.SetActive(true);
            if (card.playerNameText) card.playerNameText.text = $"P{playerId}";
            if (card.youBadge) card.youBadge.SetActive(playerId == localPlayerId);
            int capacity = getBombCapacity != null ? getBombCapacity(playerId) : ProtocolV5.InitialCapacity;
            ApplyBombCapacity(card, capacity);
            ApplyAliveState(card, true, "Còn sống");
        }

        if (!gameObject.activeSelf) gameObject.SetActive(true);
        SyncPingSubscription();
    }

    public void Hide()
    {
        playerToSlot.Clear();
        if (gameObject.activeSelf) gameObject.SetActive(false);
    }

    public void SetPlayerAlive(int playerId, bool isAlive, string reasonLabel = null)
    {
        if (!playerToSlot.TryGetValue(playerId, out int slot) || (uint)slot >= (uint)cards.Length) return;
        ApplyAliveState(cards[slot], isAlive, reasonLabel);
    }

    public void SetPlayerBombCapacity(int playerId, int capacity)
    {
        if (!playerToSlot.TryGetValue(playerId, out int slot) || (uint)slot >= (uint)cards.Length) return;
        ApplyBombCapacity(cards[slot], capacity);
    }

    public void SetPing(int? pingMs)
    {
        if (!pingText) return;
        pingText.text = pingMs.HasValue ? $"Ping: {pingMs.Value} ms" : "Ping: --";
    }

    public void SetMatchBanner(int roundId, MatchPhase phase, int aliveCount, int totalCount,
        int winnerId, int localPlayerId)
    {
        if (!matchBannerText) return;
        if (phase == MatchPhase.Finished)
        {
            string outcome = winnerId == 0
                ? "Hòa!"
                : winnerId == localPlayerId
                    ? "Bạn thắng!"
                    : $"P{winnerId} thắng!";
            matchBannerText.text = $"Ván {roundId}  •  {outcome}";
            return;
        }
        matchBannerText.text = $"Ván {roundId}  •  Còn sống: {aliveCount}/{totalCount}";
    }

    private void SyncPingSubscription()
    {
        Client current = Client.instance;
        if (subscribedClient != current)
        {
            UnsubscribePing();
            if (current != null)
            {
                current.OnUdpPingUpdated += SetPing;
                subscribedClient = current;
            }
        }
        SetPing(current != null ? current.UdpPingMs : null);
    }

    private void UnsubscribePing()
    {
        if (subscribedClient == null) return;
        subscribedClient.OnUdpPingUpdated -= SetPing;
        subscribedClient = null;
    }

    private void ApplyAliveState(PlayerCardView card, bool isAlive, string reasonLabel)
    {
        if (card == null) return;
        if (card.canvasGroup) card.canvasGroup.alpha = 1f;
        ApplyCardBrightness(card, isAlive);
        if (!card.statusText) return;

        card.statusText.text = isAlive
            ? (string.IsNullOrEmpty(reasonLabel) ? "Còn sống" : reasonLabel)
            : (string.IsNullOrEmpty(reasonLabel) ? "Đã bị loại" : reasonLabel);
        card.statusText.color = isAlive ? AliveStatusColor : EliminatedStatusColor;
    }

    private void ApplyCardBrightness(PlayerCardView card, bool isAlive)
    {
        if (!card.root) return;
        if (!cardGraphics.TryGetValue(card, out var entries))
        {
            Graphic[] found = card.root.GetComponentsInChildren<Graphic>(true);
            var list = new List<(Graphic, Color)>(found.Length);
            for (int i = 0; i < found.Length; i++)
            {
                Graphic g = found[i];
                if (!g || g == card.statusText) continue;
                list.Add((g, g.color));
            }
            entries = list.ToArray();
            cardGraphics[card] = entries;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            (Graphic g, Color c) = entries[i];
            if (!g) continue;
            g.color = isAlive
                ? c
                : new Color(c.r * EliminatedBrightness, c.g * EliminatedBrightness, c.b * EliminatedBrightness, c.a);
        }
    }

    private static void ApplyBombCapacity(PlayerCardView card, int capacity)
    {
        if (card?.bombText == null) return;
        int clamped = Mathf.Clamp(capacity, 0, ProtocolV5.MaximumCapacity);
        card.bombText.text = $"Bom: {clamped}/{ProtocolV5.MaximumCapacity}";
    }
}
