using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using TMPro;

public class TestStage1CompletionController : MonoBehaviour
{
    private const string CompleteUiName = "CompleteUI";
    private const string ConnectionSceneName = "ConnectionScene";
    private const string CompleteUiBackgroundName = "BG";
    private const string WinGraphicName = "win";
    private const string VrSceneName = "TestStage1_VR";
    private static readonly Vector2 CompleteUiDesignSize = new Vector2(2000f, 1500f);

    private readonly List<GameObject> completeUis = new List<GameObject>();
    private readonly List<CompleteUiBinding> completeUiBindings = new List<CompleteUiBinding>();
    private readonly List<Button> homeButtons = new List<Button>();
    private bool initialized;
    private bool subscribed;
    private bool completeUiVisible;
    private Texture winTexture;
    private Canvas vrCompleteCanvas;
    private TMP_Text vrStatisticsText;

    private void OnEnable()
    {
        SubscribeTaskEvents();
    }

    private void Update()
    {
        if (!initialized)
        {
            TryInitialize();
        }

        RefreshCompleteUi();
        if (completeUiVisible)
        {
            RefreshCompleteUiLayout();
        }
    }

    private void OnDisable()
    {
        UnsubscribeTaskEvents();
        RemoveButtonListeners();
    }

    private void OnDestroy()
    {
        UnsubscribeTaskEvents();
        RemoveButtonListeners();
    }

    private void TryInitialize()
    {
        CollectCompleteUis();
        if (completeUis.Count == 0)
        {
            return;
        }

        if (IsVrScene())
        {
            foreach (var completeUi in completeUis)
            {
                var winGraphic = FindChildByName(completeUi.transform, WinGraphicName);
                var image = winGraphic == null ? null : winGraphic.GetComponent<RawImage>();
                if (image != null && image.texture != null)
                {
                    winTexture = image.texture;
                    break;
                }
            }
        }

        foreach (var completeUi in completeUis)
        {
            if (completeUi == null)
            {
                continue;
            }

            RegisterCompleteUiBinding(completeUi);

            var graphics = completeUi.GetComponentsInChildren<Graphic>(true);
            foreach (var graphic in graphics)
            {
                if (graphic != null) graphic.raycastTarget = false;
            }

            var buttons = completeUi.GetComponentsInChildren<Button>(true);
            foreach (var button in buttons)
            {
                if (button == null || homeButtons.Contains(button) || !IsHomeButton(button)) continue;

                if (IsVrScene())
                {
                    button.gameObject.SetActive(false);
                    continue;
                }

                if (button.targetGraphic != null) button.targetGraphic.raycastTarget = true;
                button.interactable = true;
                button.onClick.AddListener(ReturnToConnectionScene);
                homeButtons.Add(button);
            }

            completeUi.SetActive(false);
        }

        initialized = true;
        completeUiVisible = false;
        RefreshCompleteUiLayout();
        RefreshCompleteUi();
    }

    private void CollectCompleteUis()
    {
        completeUis.Clear();
        var scene = SceneManager.GetActiveScene();
        foreach (var rootObject in scene.GetRootGameObjects())
        {
            CollectCompleteUis(rootObject.transform);
        }
    }

    private void CollectCompleteUis(Transform parent)
    {
        if (string.Equals(parent.name, CompleteUiName, StringComparison.Ordinal))
        {
            completeUis.Add(parent.gameObject);
        }

        for (var i = 0; i < parent.childCount; i++)
        {
            CollectCompleteUis(parent.GetChild(i));
        }
    }

    private void RefreshCompleteUi()
    {
        if (!initialized)
        {
            return;
        }

        var shouldShow = TestStage1QuestSystem.IsRunComplete;

        if (completeUiVisible == shouldShow)
        {
            return;
        }

        completeUiVisible = shouldShow;
        foreach (var completeUi in completeUis)
        {
            if (completeUi != null)
            {
                completeUi.SetActive(shouldShow && !IsVrScene());
            }
        }

        if (shouldShow)
        {
            if (IsVrScene())
            {
                SetVrCompleteCanvasVisible(true);
                ApplyVrStatisticsText();
                return;
            }

            foreach (var button in homeButtons)
            {
                if (button != null) button.interactable = true;
            }
            ApplyStatisticsText();
            RefreshCompleteUiLayout();
        }
        else if (IsVrScene())
        {
            SetVrCompleteCanvasVisible(false);
        }
    }

    private void ApplyStatisticsText()
    {
        foreach (var completeUi in completeUis)
        {
            if (completeUi == null) continue;
            var texts = completeUi.GetComponentsInChildren<TMP_Text>(true);
            TMP_Text target = null;
            foreach (var text in texts) if (text != null && (text.name.IndexOf("stat", StringComparison.OrdinalIgnoreCase) >= 0 || text.name.IndexOf("result", StringComparison.OrdinalIgnoreCase) >= 0)) { target = text; break; }
            if (target == null)
            {
                var statsObject = new GameObject("RunStatistics", typeof(RectTransform), typeof(TextMeshProUGUI));
                statsObject.transform.SetParent(completeUi.transform, false);
                var rect = statsObject.GetComponent<RectTransform>();
                rect.anchorMin = new Vector2(.25f, .25f); rect.anchorMax = new Vector2(.75f, .68f);
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                target = statsObject.GetComponent<TextMeshProUGUI>();
                target.alignment = TextAlignmentOptions.Center;
                target.fontSize = 36f;
                target.color = Color.white;
            }
            if (target != null)
            {
                var chineseFont = FindChineseFont();
                if (chineseFont != null) target.font = chineseFont;
                target.raycastTarget = false;
                target.text = TestStage1QuestSystem.GetStatisticsText();
            }
        }
    }

    private static bool IsHomeButton(Button button)
    {
        if (string.Equals(button.name, "HomeButton", StringComparison.OrdinalIgnoreCase)) return true;
        var label = button.GetComponentInChildren<TMP_Text>(true);
        return label != null && string.Equals(label.text.Trim(), "回首頁", StringComparison.Ordinal);
    }

    private static bool IsVrScene()
    {
        return string.Equals(SceneManager.GetActiveScene().name, VrSceneName, StringComparison.Ordinal);
    }

    private static Transform FindChildByName(Transform parent, string targetName)
    {
        if (string.Equals(parent.name, targetName, StringComparison.Ordinal)) return parent;
        for (var i = 0; i < parent.childCount; i++)
        {
            var match = FindChildByName(parent.GetChild(i), targetName);
            if (match != null) return match;
        }
        return null;
    }

    private static TMP_FontAsset FindChineseFont()
    {
        foreach (var font in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
        {
            if (font != null && font.HasCharacter('完') && font.HasCharacter('務') && font.HasCharacter('統'))
                return font;
        }
        return null;
    }

    private void SetVrCompleteCanvasVisible(bool visible)
    {
        if (!visible)
        {
            if (vrCompleteCanvas != null) vrCompleteCanvas.gameObject.SetActive(false);
            return;
        }

        if (vrCompleteCanvas == null) CreateVrCompleteCanvas();
        if (vrCompleteCanvas != null) vrCompleteCanvas.gameObject.SetActive(true);
    }

    private void CreateVrCompleteCanvas()
    {
        var headCamera = Camera.main;
        if (headCamera == null)
        {
            Debug.LogWarning("[TestStage1CompletionController] VR win panel could not find the headset camera.", this);
            return;
        }

        var canvasObject = new GameObject("VRYouWinCanvas", typeof(RectTransform), typeof(Canvas));
        canvasObject.transform.SetParent(headCamera.transform, false);
        canvasObject.transform.localPosition = new Vector3(0f, 0f, 2f);
        canvasObject.transform.localRotation = Quaternion.identity;
        canvasObject.transform.localScale = Vector3.one * .001f;

        vrCompleteCanvas = canvasObject.GetComponent<Canvas>();
        vrCompleteCanvas.renderMode = RenderMode.WorldSpace;
        vrCompleteCanvas.worldCamera = headCamera;
        vrCompleteCanvas.sortingOrder = 100;
        var canvasRect = canvasObject.GetComponent<RectTransform>();
        canvasRect.sizeDelta = new Vector2(2000f, 1500f);

        var backgroundObject = new GameObject("Background", typeof(RectTransform), typeof(Image));
        backgroundObject.transform.SetParent(canvasObject.transform, false);
        var backgroundRect = backgroundObject.GetComponent<RectTransform>();
        backgroundRect.anchorMin = Vector2.zero;
        backgroundRect.anchorMax = Vector2.one;
        backgroundRect.offsetMin = Vector2.zero;
        backgroundRect.offsetMax = Vector2.zero;
        backgroundObject.GetComponent<Image>().color = new Color(0f, 0f, 0f, .72f);

        if (winTexture != null)
        {
            var winObject = new GameObject("YouWin", typeof(RectTransform), typeof(RawImage));
            winObject.transform.SetParent(canvasObject.transform, false);
            var winRect = winObject.GetComponent<RectTransform>();
            winRect.anchorMin = winRect.anchorMax = new Vector2(.5f, .82f);
            winRect.pivot = new Vector2(.5f, .5f);
            winRect.anchoredPosition = Vector2.zero;
            winRect.sizeDelta = new Vector2(1200f, 360f);
            var winImage = winObject.GetComponent<RawImage>();
            winImage.texture = winTexture;
            winImage.raycastTarget = false;
        }

        var statisticsObject = new GameObject("VRRunStatistics", typeof(RectTransform), typeof(TextMeshProUGUI));
        statisticsObject.transform.SetParent(canvasObject.transform, false);
        var statisticsRect = statisticsObject.GetComponent<RectTransform>();
        statisticsRect.anchorMin = new Vector2(.15f, .2f);
        statisticsRect.anchorMax = new Vector2(.85f, .66f);
        statisticsRect.offsetMin = statisticsRect.offsetMax = Vector2.zero;
        vrStatisticsText = statisticsObject.GetComponent<TextMeshProUGUI>();
        vrStatisticsText.alignment = TextAlignmentOptions.Center;
        vrStatisticsText.fontSize = 64f;
        vrStatisticsText.color = Color.white;
        vrStatisticsText.raycastTarget = false;
        var chineseFont = FindChineseFont();
        if (chineseFont != null) vrStatisticsText.font = chineseFont;
    }

    private void ApplyVrStatisticsText()
    {
        if (vrStatisticsText != null)
            vrStatisticsText.text = TestStage1QuestSystem.GetStatisticsText();
    }

    private void RefreshCompleteUiLayout()
    {
        foreach (var binding in completeUiBindings)
        {
            binding.ApplyResponsiveScale(CompleteUiDesignSize);
        }
    }

    private void RegisterCompleteUiBinding(GameObject completeUi)
    {
        var rectTransform = completeUi.GetComponent<RectTransform>();
        if (rectTransform == null)
        {
            return;
        }

        StretchToParent(rectTransform);
        completeUiBindings.Add(new CompleteUiBinding(rectTransform));
    }

    private static void StretchToParent(RectTransform rectTransform)
    {
        rectTransform.anchorMin = Vector2.zero;
        rectTransform.anchorMax = Vector2.one;
        rectTransform.anchoredPosition = Vector2.zero;
        rectTransform.sizeDelta = Vector2.zero;
        rectTransform.pivot = new Vector2(0.5f, 0.5f);
    }

    private void SubscribeTaskEvents()
    {
        if (subscribed)
        {
            return;
        }

        TestStage1QuestSystem.RunCompleted += OnRunCompleted;
        subscribed = true;
    }

    private void UnsubscribeTaskEvents()
    {
        if (!subscribed)
        {
            return;
        }

        TestStage1QuestSystem.RunCompleted -= OnRunCompleted;
        subscribed = false;
    }

    private void OnTaskCompletedChanged(bool isCompleted)
    {
        RefreshCompleteUi();
    }

    private void OnRunCompleted() { RefreshCompleteUi(); }

    private void RemoveButtonListeners()
    {
        foreach (var button in homeButtons)
        {
            if (button != null)
            {
                button.onClick.RemoveListener(ReturnToConnectionScene);
            }
        }

        homeButtons.Clear();
    }

    private void ReturnToConnectionScene()
    {
        TestStage1Bootstrap.ResetRuntimeState();

        var networkManager = NetworkManager.Singleton;
        if (networkManager != null && networkManager.IsListening && networkManager.IsServer)
        {
            networkManager.SceneManager.LoadScene(ConnectionSceneName, LoadSceneMode.Single);
            return;
        }

        if (networkManager != null && networkManager.IsListening)
        {
            networkManager.Shutdown();
        }

        SceneManager.LoadScene(ConnectionSceneName, LoadSceneMode.Single);
    }

    private sealed class CompleteUiBinding
    {
        private readonly RectTransform root;
        private readonly RectTransform[] directChildren;
        private readonly Vector3[] baseScales;
        private readonly bool[] stretchChildren;
        private Vector2 lastRootSize;

        public CompleteUiBinding(RectTransform root)
        {
            this.root = root;
            directChildren = new RectTransform[root.childCount];
            baseScales = new Vector3[root.childCount];
            stretchChildren = new bool[root.childCount];

            for (var i = 0; i < root.childCount; i++)
            {
                directChildren[i] = root.GetChild(i) as RectTransform;
                baseScales[i] = directChildren[i] == null ? Vector3.one : directChildren[i].localScale;
                stretchChildren[i] = IsFullscreenBackground(directChildren[i]);

                if (stretchChildren[i])
                {
                    StretchToParent(directChildren[i]);
                }
            }
        }

        public void ApplyResponsiveScale(Vector2 designSize)
        {
            if (root == null || designSize.x <= 0f || designSize.y <= 0f)
            {
                return;
            }

            var rootSize = root.rect.size;
            if (rootSize == lastRootSize)
            {
                return;
            }

            lastRootSize = rootSize;
            var scale = Mathf.Min(rootSize.x / designSize.x, rootSize.y / designSize.y);
            scale = Mathf.Max(0.01f, scale);

            for (var i = 0; i < directChildren.Length; i++)
            {
                if (directChildren[i] != null)
                {
                    if (stretchChildren[i])
                    {
                        directChildren[i].localScale = Vector3.one;
                        StretchToParent(directChildren[i]);
                    }
                    else
                    {
                        directChildren[i].localScale = baseScales[i] * scale;
                    }
                }
            }
        }

        private static bool IsFullscreenBackground(RectTransform rectTransform)
        {
            return rectTransform != null
                && string.Equals(rectTransform.name, CompleteUiBackgroundName, StringComparison.Ordinal);
        }
    }
}
