using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace LilithBridge;

internal sealed partial class NativeHistoryWindow
{
    private DeliveredFileView? _files;
    private Texture2D? _picture;
    private RawImage? _thumbnail, _full;
    private RectTransform? _zoom;
    private Texture2D? _ringTexture;
    private RectTransform? _zoomBar, _largeRing, _smallRing;
    private TMP_Text? _zoomHint, _zoomDiscuss, _unmark;

    private PendingChatAttachment? PointAtFile()
    {
        if (_anchor == _focus) return _files!.Point();
        if (_page == null || _bodyInput == null) return null;
        return _files!.PointFromDisplay(_page.Text, _bodyInput.text, _anchor, _focus);
    }

    private void CreateFileImage(Transform panel, Transform surface)
    {
        _thumbnail = Box("DeliveredPicture", panel, new Vector2(0,-38), Vector2.zero).gameObject.AddComponent<RawImage>();
        _zoom = Box("PictureView", surface, Vector2.zero, Vector2.zero);
        _zoom.anchorMin = Vector2.zero;
        _zoom.anchorMax = Vector2.one;
        _zoom.offsetMin = _zoom.offsetMax = Vector2.zero;
        _zoom.gameObject.AddComponent<Image>().color = new Color(.03f,.04f,.07f,.96f);
        _full = Box("Original", _zoom, Vector2.zero, Vector2.zero).gameObject.AddComponent<RawImage>();
        void Bind(Graphic target, Action click)
        {
            var button = target.gameObject.AddComponent<Button>();
            button.targetGraphic = target;
            button.transition = Selectable.Transition.None;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            button.onClick.AddListener((UnityEngine.Events.UnityAction)(() =>
            {
                NativeUiInputGate.ClaimPointer();
                if (_picture != null) click();
            }));
        }
        Bind(_thumbnail, () => { _zoom.gameObject.SetActive(true); FitZoom(); });
        Bind(_zoom.GetComponent<Image>(), CloseZoom);
        Bind(_full, PickPixel);

        _zoomBar = Box("PictureActions", _zoom, new Vector2(0,32), new Vector2(480,46));
        _zoomBar.anchorMin = _zoomBar.anchorMax = new Vector2(.5f,0);
        _zoomHint = Label(_zoomBar, "点图可指一处", new Vector2(-166,0), new Vector2(140,38), 17);
        _zoomHint.alignment = TextAlignmentOptions.Center;
        _unmark = Button(_zoomBar,"清除圈选",new Vector2(-166,0),new Vector2(132,38),() =>
        {
            NativeUiInputGate.ClaimPointer();
            _files?.Mark(null);
            ShowMark();
        });
        _zoomDiscuss = Button(_zoomBar,"聊这件",Vector2.zero,new Vector2(142,38),() =>
        {
            CloseZoom();
            Discuss();
        });
        Button(_zoomBar,"返回",new Vector2(166,0),new Vector2(132,38),CloseZoom);
        ClearFileImage();
    }

    private void CloseZoom()
    {
        NativeUiInputGate.ClaimPointer();
        _zoom!.gameObject.SetActive(false);
    }

    private void FitZoom()
    {
        float scale = Mathf.Min(Mathf.Max(1,_viewport!.rect.width-40)/_picture!.width,
            Mathf.Max(1,_viewport.rect.height-88)/_picture.height);
        _full!.rectTransform.anchoredPosition = new Vector2(0,24);
        _full.rectTransform.sizeDelta = new Vector2(_picture.width * scale,_picture.height * scale);
        _zoomBar!.localScale = Vector3.one * Mathf.Clamp((_viewport.rect.width-12)/480f,.2f,1f);
    }

    private void PickPixel()
    {
        if (_files?.Current?.Picture is not { } image) return;
        var rect = _full!.rectTransform;
        // ScreenSpaceOverlay. The fitted RawImage excludes the surrounding margins.
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, Input.mousePosition, null, out var hit)) return;
        var bounds = rect.rect;
        var point = DeliveryPoint.FromNormalized((hit.x - bounds.xMin) / bounds.width,
            (bounds.yMax - hit.y) / bounds.height, image.Width, image.Height);
        if (point == null) return;
        _files.Mark(point);
        ShowMark();
    }

    private void ShowMark()
    {
        var mark = _files?.Current?.Mark;
        _zoomHint!.gameObject.SetActive(mark == null);
        _unmark!.transform.parent.gameObject.SetActive(mark != null);
        _zoomDiscuss!.text = _discuss!.text = mark == null ? "聊这件" : "聊这里";
        _status!.text = _files!.Status + (mark == null ? "" : "   ·   已圈选，放大可改");
        if (mark == null)
        {
            if (_largeRing != null) _largeRing.gameObject.SetActive(false);
            if (_smallRing != null) _smallRing.gameObject.SetActive(false);
            return;
        }
        // Anchor at the centre of the chosen source pixel even after a resize.
        var anchor = new Vector2((mark.X + .5f)/mark.Width, 1f - (mark.Y + .5f)/mark.Height);
        void Place(RectTransform ring)
        {
            ring.anchorMin = ring.anchorMax = anchor;
            ring.anchoredPosition = Vector2.zero;
            ring.gameObject.SetActive(true);
        }
        Place(_largeRing ??= CreateRing(_full!.transform, 40));
        Place(_smallRing ??= CreateRing(_thumbnail!.transform, 25));
    }

    private RectTransform CreateRing(Transform parent, float diameter)
    {
        // One shared UI texture, built only on first use. Never draw into the file preview.
        if (_ringTexture == null)
        {
            const int size = 64;
            var pixels = new Color32[size*size];
            for (int y=0; y<size; y++)
            for (int x=0; x<size; x++)
            {
                float dx = x-31.5f, dy = y-31.5f;
                float r2 = dx*dx + dy*dy;
                if (r2 >= 22*22 && r2 <= 31*31)
                    pixels[y*size+x] = r2 >= 24*24 && r2 <= 29*29
                        ? new Color32(220,48,73,255) : new Color32(255,255,255,235);
            }
            _ringTexture = new Texture2D(size,size,TextureFormat.RGBA32,false);
            _ringTexture.SetPixels32(pixels);
            _ringTexture.Apply(false,true);
        }
        var ring = Box("PicturePoint",parent,Vector2.zero,new Vector2(diameter,diameter));
        var graphic = ring.gameObject.AddComponent<RawImage>();
        graphic.raycastTarget = false;
        graphic.texture = _ringTexture;
        return ring;
    }

    private void ReleasePointRing()
    {
        if (_ringTexture != null) UnityEngine.Object.Destroy(_ringTexture);
        _ringTexture = null;
        _largeRing = _smallRing = null;
    }

    private void ClearFileImage()
    {
        if (_zoom != null) _zoom.gameObject.SetActive(false);
        if (_largeRing != null) _largeRing.gameObject.SetActive(false);
        if (_smallRing != null) _smallRing.gameObject.SetActive(false);
        if (_thumbnail != null) { _thumbnail.texture = null; _thumbnail.gameObject.SetActive(false); }
        if (_full != null) _full.texture = null;
        if (_scroll != null) _scroll.gameObject.SetActive(true);
        if (_picture != null) UnityEngine.Object.Destroy(_picture);
        _picture = null;
    }

    private void RenderFile(DeliveredFileView files)
    {
        _heading!.text = "工作台 · 结果";
        _notice!.text = files.Caption;
        _notice.fontSize = 18;
        _status!.text = files.Status;
        _hint!.text = "查找文件名";
        _discuss!.transform.parent.gameObject.SetActive(files.Current != null && _discussPage != null);
        _discuss.text = "聊这件";
        _earlier!.text = "早一件";
        _later!.text = "晚一件";
        if (files.Current?.Picture is not { } image) return;
        try
        {
            var bytes = Convert.FromBase64String(image.DataUrl.Substring(image.DataUrl.IndexOf(',') + 1));
            _picture = new Texture2D(2,2,TextureFormat.RGBA32,false);
            if (!ImageConversion.LoadImage(_picture,bytes,true)) throw new InvalidOperationException();
            _thumbnail!.texture = _full!.texture = _picture;
            float scale = Mathf.Min(704f / _picture.width, 416f / _picture.height);
            _thumbnail.rectTransform.sizeDelta = new Vector2(_picture.width * scale, _picture.height * scale);
            _scroll!.gameObject.SetActive(false);
            _thumbnail.gameObject.SetActive(true);
            ShowMark();
        }
        catch
        {
            ClearFileImage();
            _status.text = "图片预览失败，原件可从工作台文件夹打开";
        }
    }
}
