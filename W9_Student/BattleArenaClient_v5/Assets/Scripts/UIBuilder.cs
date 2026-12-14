using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BattleArena
{
    /// <summary>
    /// 코드로 UI를 만들어주는 유틸리티
    /// Canvas, Text 등을 런타임에 생성합니다.
    /// </summary>
    public static class UIBuilder
    {
        private static Font _defaultFont;

        public static Font DefaultFont
        {
            get
            {
                if (_defaultFont == null)
                {
                    // Unity 6 내장 폰트
                    _defaultFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");

                    // 구버전 대응
                    if (_defaultFont == null)
                        _defaultFont = Resources.GetBuiltinResource<Font>("Arial.ttf");

                    // 그래도 없으면 OS 폰트
                    if (_defaultFont == null)
                        _defaultFont = Font.CreateDynamicFontFromOSFont("Arial", 16);
                }
                return _defaultFont;
            }
        }

        /// <summary>화면 전체를 덮는 Canvas 생성</summary>
        public static Canvas CreateCanvas(string name)
        {
            GameObject go = new GameObject(name);

            Canvas canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;

            CanvasScaler scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode         = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280, 720);
            scaler.matchWidthOrHeight  = 0.5f;

            go.AddComponent<GraphicRaycaster>();

            return canvas;
        }

        /// <summary>텍스트 생성</summary>
        public static Text CreateText(
            Transform parent, string name, string content,
            int fontSize, Color color,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot,
            Vector2 anchoredPos, Vector2 sizeDelta,
            TextAnchor alignment = TextAnchor.MiddleLeft,
            FontStyle style = FontStyle.Normal)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin        = anchorMin;
            rt.anchorMax        = anchorMax;
            rt.pivot            = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta        = sizeDelta;

            Text text = go.AddComponent<Text>();
            text.text      = content;
            text.font      = DefaultFont;
            text.fontSize  = fontSize;
            text.color     = color;
            text.alignment = alignment;
            text.fontStyle = style;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.verticalOverflow   = VerticalWrapMode.Overflow;

            return text;
        }

        /// <summary>배경 패널 생성</summary>
        public static Image CreatePanel(
            Transform parent, string name, Color color,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot,
            Vector2 anchoredPos, Vector2 sizeDelta)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin        = anchorMin;
            rt.anchorMax        = anchorMax;
            rt.pivot            = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta        = sizeDelta;

            Image img = go.AddComponent<Image>();
            img.color = color;

            return img;
        }

        // ═══════════════════════════════════════
        // 기말 추가 : 버튼 · 입력칸
        //   v5 는 키보드만 썼는데, 닉네임 입력 · 스테이지 고르기 · 채팅 때문에 추가했습니다.
        //   버튼과 입력칸이 클릭을 받으려면 씬에 EventSystem 이 하나 있어야 합니다.
        // ═══════════════════════════════════════

        /// <summary>EventSystem 이 없으면 만듭니다 (없으면 버튼이 안 눌림)</summary>
        public static void EnsureEventSystem()
        {
            if (Object.FindFirstObjectByType<EventSystem>() != null) return;

            GameObject go = new GameObject("EventSystem");
            go.AddComponent<EventSystem>();
            go.AddComponent<StandaloneInputModule>();   // 예전 Input Manager 방식 (v5 와 같음)
        }

        /// <summary>글자가 들어간 버튼</summary>
        public static Button CreateButton(
            Transform parent, string name, string label,
            Vector2 anchor, Vector2 anchoredPos, Vector2 sizeDelta,
            Color color, UnityAction onClick, int fontSize = 22)
        {
            Image img = CreatePanel(parent, name, color, anchor, anchor, new Vector2(0.5f, 0.5f),
                                    anchoredPos, sizeDelta);

            Button button = img.gameObject.AddComponent<Button>();
            button.targetGraphic = img;
            button.onClick.AddListener(onClick);

            CreateText(img.transform, "Label", label, fontSize, Color.white,
                Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                Vector2.zero, Vector2.zero, TextAnchor.MiddleCenter, FontStyle.Bold);

            return button;
        }

        /// <summary>한 줄 입력칸 (한글 입력도 됨)</summary>
        public static InputField CreateInputField(
            Transform parent, string name, string placeholder,
            Vector2 anchor, Vector2 anchoredPos, Vector2 sizeDelta,
            int characterLimit, int fontSize = 24)
        {
            Image bg = CreatePanel(parent, name, new Color(0.18f, 0.21f, 0.36f), anchor, anchor,
                                   new Vector2(0.5f, 0.5f), anchoredPos, sizeDelta);

            Text text = CreateText(bg.transform, "Text", "", fontSize, Color.white,
                Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                Vector2.zero, new Vector2(-24, 0), TextAnchor.MiddleLeft);
            text.supportRichText    = false;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;

            Text hint = CreateText(bg.transform, "Placeholder", placeholder, fontSize,
                new Color(0.55f, 0.60f, 0.75f),
                Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                Vector2.zero, new Vector2(-24, 0), TextAnchor.MiddleLeft, FontStyle.Italic);

            InputField field = bg.gameObject.AddComponent<InputField>();
            field.targetGraphic  = bg;
            field.textComponent  = text;
            field.placeholder    = hint;
            field.characterLimit = characterLimit;
            field.lineType       = InputField.LineType.SingleLine;

            return field;
        }
    }
}
