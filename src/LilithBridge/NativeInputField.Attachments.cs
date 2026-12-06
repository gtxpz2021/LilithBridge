using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace LilithBridge;

internal sealed partial class NativeInputField
{
    private RectTransform? _attachButtonRect;
    private Image? _attachButtonImage;
    private TMP_Text? _attachButtonLabel;
    private RectTransform? _attachChipRect;
    private Image? _attachChipImage;
    private TMP_Text? _attachChipLabel;
    private PendingChatAttachment? _pendingAttachment;
    private string _attachNoticeText = "";
    private Action? _onPickAttachment;

    public bool HasPendingAttachment => _pendingAttachment != null;
    public PendingChatAttachment? PendingAttachment => _pendingAttachment;

    private bool HasVisibleAttachmentBanner =>
        _attachChipRect != null && _attachChipRect.gameObject.activeSelf;

    internal bool ContainsAttachmentPointer(Vector3 point) =>
        (_attachButtonRect != null && _attachButtonRect.gameObject.activeSelf
            && RectTransformUtility.RectangleContainsScreenPoint(_attachButtonRect, point, null))
        || (_attachChipRect != null && _attachChipRect.gameObject.activeSelf
            && RectTransformUtility.RectangleContainsScreenPoint(_attachChipRect, point, null));

    private void CreateAttachmentControls(GameObject fieldGo, TMP_Text styleSource)
    {
        var btnGo = new GameObject("AttachmentPickButton");
        btnGo.AddComponent<RectTransform>();
        btnGo.transform.SetParent(fieldGo.transform, false);
        var btnRect = btnGo.GetComponent<RectTransform>();
        btnRect.anchorMin = btnRect.anchorMax = new Vector2(0.5f, 0.5f);
        btnRect.anchoredPosition = new Vector2(-285f, 0f);
        btnRect.sizeDelta = new Vector2(36f, 36f);

        var img = btnGo.AddComponent<Image>();
        NativeMenuStyle.Paint(img, new Color(0.11f, 0.17f, 0.22f, 1f));
        var btn = btnGo.AddComponent<Button>();
        btn.targetGraphic = img;
        var nav = btn.navigation;
        nav.mode = Navigation.Mode.None;
        btn.navigation = nav;
        var colors = btn.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(0.84f, 0.95f, 1f, 1f);
        colors.pressedColor = new Color(0.65f, 0.84f, 0.88f, 1f);
        colors.selectedColor = Color.white;
        colors.fadeDuration = 0.08f;
        btn.colors = colors;
        btn.onClick.AddListener((UnityEngine.Events.UnityAction)(() =>
        {
            NativeUiInputGate.ClaimPointer();
            _onPickAttachment?.Invoke();
        }));

        var labelGo = new GameObject("Label");
        labelGo.AddComponent<RectTransform>();
        labelGo.transform.SetParent(btnGo.transform, false);
        var label = labelGo.AddComponent<TextMeshProUGUI>();
        label.font = styleSource.font;
        label.fontSize = 21f;
        label.text = "+";
        label.color = new Color(0.90f, 0.94f, 0.96f, 1f);
        label.richText = false;
        label.raycastTarget = false;
        label.enableWordWrapping = false;
        label.alignment = TextAlignmentOptions.Center;
        var labelRect = label.rectTransform;
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = Vector2.zero;
        labelRect.offsetMax = Vector2.zero;

        // Removable attachment / feedback chip directly above the input box
        var chipGo = new GameObject("AttachmentChip");
        chipGo.AddComponent<RectTransform>();
        chipGo.transform.SetParent(fieldGo.transform, false);
        var chipRect = chipGo.GetComponent<RectTransform>();
        chipRect.anchorMin = chipRect.anchorMax = new Vector2(0.5f, 1f);
        chipRect.pivot = new Vector2(0.5f, 0f);
        chipRect.anchoredPosition = new Vector2(0f, 8f);
        chipRect.sizeDelta = new Vector2(430f, 28f);

        var chipImg = chipGo.AddComponent<Image>();
        NativeMenuStyle.Paint(chipImg, new Color(0.08f, 0.14f, 0.19f, 0.95f));
        var chipBtn = chipGo.AddComponent<Button>();
        chipBtn.targetGraphic = chipImg;
        var chipNav = chipBtn.navigation;
        chipNav.mode = Navigation.Mode.None;
        chipBtn.navigation = chipNav;
        chipBtn.onClick.AddListener((UnityEngine.Events.UnityAction)(() =>
        {
            NativeUiInputGate.ClaimPointer();
            ClearAttachment();
        }));

        var chipLabelGo = new GameObject("ChipLabel");
        chipLabelGo.AddComponent<RectTransform>();
        chipLabelGo.transform.SetParent(chipGo.transform, false);
        var chipLabel = chipLabelGo.AddComponent<TextMeshProUGUI>();
        chipLabel.font = styleSource.font;
        chipLabel.fontSize = 14f;
        chipLabel.color = new Color(0.84f, 0.95f, 0.98f, 0.98f);
        chipLabel.richText = false;
        chipLabel.raycastTarget = false;
        chipLabel.enableWordWrapping = false;
        chipLabel.overflowMode = TextOverflowModes.Ellipsis;
        chipLabel.alignment = TextAlignmentOptions.Center;
        var chipLabelRect = chipLabel.rectTransform;
        chipLabelRect.anchorMin = new Vector2(0.03f, 0f);
        chipLabelRect.anchorMax = new Vector2(0.97f, 1f);
        chipLabelRect.offsetMin = Vector2.zero;
        chipLabelRect.offsetMax = Vector2.zero;

        _attachButtonRect = btnRect;
        _attachButtonImage = img;
        _attachButtonLabel = label;
        _attachChipRect = chipRect;
        _attachChipImage = chipImg;
        _attachChipLabel = chipLabel;
        RefreshAttachmentVisual();
    }

    private void DestroyAttachmentControls()
    {
        _attachButtonRect = null;
        _attachButtonImage = null;
        _attachButtonLabel = null;
        _attachChipRect = null;
        _attachChipImage = null;
        _attachChipLabel = null;
        _pendingAttachment = null;
        _attachNoticeText = "";
        _onPickAttachment = null;
    }

    public void BindAttachmentPicker(Action? onPickAttachment)
    {
        _onPickAttachment = onPickAttachment;
        RefreshAttachmentVisual();
    }

    public void SetPendingAttachment(PendingChatAttachment? attachment, string notice = "")
    {
        _pendingAttachment = attachment;
        _attachNoticeText = notice ?? "";
        RefreshAttachmentVisual();
    }

    public void ClearAttachment()
    {
        _pendingAttachment = null;
        _attachNoticeText = "";
        RefreshAttachmentVisual();
    }

    public PendingChatAttachment? ConsumeAttachment()
    {
        PendingChatAttachment? current = _pendingAttachment;
        _pendingAttachment = null;
        _attachNoticeText = "";
        RefreshAttachmentVisual();
        return current;
    }

    public bool TryAttachFromClipboard(BridgeConfig config)
    {
        if (ChatAttachmentLoader.TryReadFromClipboard(config, out PendingChatAttachment? loaded, out string error)
            && loaded != null)
        {
            SetPendingAttachment(loaded);
            return true;
        }
        if (error.Length > 0)
        {
            SetPendingAttachment(_pendingAttachment, error);
            return true;
        }
        return false;
    }

    public bool TryAttachFilePath(string path, BridgeConfig config)
    {
        if (ChatAttachmentLoader.TryLoadFile(path, config, out PendingChatAttachment? loaded, out string error)
            && loaded != null)
        {
            SetPendingAttachment(loaded);
            return true;
        }
        if (error.Length > 0)
            SetPendingAttachment(_pendingAttachment, error);
        return false;
    }

    private void RefreshAttachmentVisual()
    {
        if (_attachButtonRect != null)
        {
            bool sttVisible = _sttButtonRect != null && _sttButtonRect.gameObject.activeSelf;
            _attachButtonRect.anchoredPosition = new Vector2(sttVisible ? -285f : -241f, 0f);
            if (_attachButtonImage != null && _attachButtonLabel != null)
            {
                bool active = _pendingAttachment != null;
                _attachButtonImage.color = active
                    ? new Color(0.16f, 0.36f, 0.42f, 1f)
                    : new Color(0.11f, 0.17f, 0.22f, 1f);
                _attachButtonLabel.text = active ? "附" : "+";
                _attachButtonLabel.fontSize = active ? 17f : 21f;
            }
        }

        if (_attachChipRect != null && _attachChipLabel != null && _attachChipImage != null)
        {
            bool hasItem = _pendingAttachment != null;
            bool hasNotice = _attachNoticeText.Length > 0;
            bool show = hasItem || hasNotice;
            _attachChipRect.gameObject.SetActive(show);
            if (show)
            {
                bool hasFailure = _failureNotice != null && _failureNotice.text.Length > 0;
                float y = 8f + (hasFailure ? 56f : 0f) + (HasVisibleSttNotice ? 34f : 0f);
                _attachChipRect.anchoredPosition = new Vector2(0f, y);
                if (hasItem)
                {
                    _attachChipImage.color = new Color(0.08f, 0.18f, 0.24f, 0.95f);
                    _attachChipLabel.color = new Color(0.84f, 0.96f, 1f, 0.98f);
                    _attachChipLabel.text = _pendingAttachment!.SummaryLabel + "  · 点此移除";
                }
                else
                {
                    _attachChipImage.color = new Color(0.24f, 0.14f, 0.12f, 0.94f);
                    _attachChipLabel.color = new Color(1f, 0.82f, 0.72f, 0.98f);
                    _attachChipLabel.text = _attachNoticeText + "  · 点此关闭";
                }
            }
        }
    }
}
