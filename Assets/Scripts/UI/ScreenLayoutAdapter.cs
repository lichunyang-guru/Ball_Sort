using UnityEngine;

[DisallowMultipleComponent]
public class ScreenLayoutAdapter : MonoBehaviour
{
    public enum LayoutOrientation
    {
        Portrait,
        Landscape
    }

    public enum CameraAdaptMode
    {
        Auto,
        FieldOfView,
        OrthographicSize
    }

    [System.Serializable]
    public class UiLayoutSettings
    {
        [Tooltip("竖屏时目标 UI 的 anchoredPosition。")]
        public Vector2 portraitAnchoredPosition;
        [Tooltip("横屏时目标 UI 的 anchoredPosition。")]
        public Vector2 landscapeAnchoredPosition;
        [Tooltip("UI 可占用的父容器宽度比例。0 表示沿用原宽度。")]
        [Range(0f, 1f)] public float portraitWidthFraction;
        [Range(0f, 1f)] public float landscapeWidthFraction;
        [Min(0f)] public float maxWidth;
    }

    [System.Serializable]
    public class CameraLayoutSettings
    {
        [Tooltip("竖屏时透视相机使用的 Field Of View。")]
        public float portraitFieldOfView = 60f;
        [Tooltip("横屏时透视相机使用的 Field Of View。")]
        public float landscapeFieldOfView = 60f;
        [Tooltip("竖屏时正交相机使用的 Orthographic Size。")]
        public float portraitOrthographicSize = 5f;
        [Tooltip("横屏时正交相机使用的 Orthographic Size。")]
        public float landscapeOrthographicSize = 5f;
        [Tooltip("竖屏时至少要看到的世界宽度；小于等于 0 时不限制。")]
        public float portraitMinWorldWidth = 6.75f;
        [Tooltip("横屏时至少要看到的世界宽度；小于等于 0 时不限制。")]
        public float landscapeMinWorldWidth = 0f;
    }

    [Header("Targets")]
    [Tooltip("顶部 UI 容器，竖屏锚到顶部中间，横屏锚到左侧中间。")]
    public RectTransform topUi;
    [Tooltip("游戏主体根节点，预留给布局扩展使用。")]
    public Transform gameRoot;
    [Tooltip("底部 UI 容器，竖屏锚到底部中间，横屏锚到右侧中间。")]
    public RectTransform bottomUi;
    [Tooltip("需要随横竖屏调整参数的相机。")]
    public Camera targetCamera;

    [Header("Scenery")]
    [SerializeField] private SpriteRenderer backdrop;
    [SerializeField] private Sprite portraitBackdrop;
    [SerializeField] private Sprite landscapeBackdrop;
    [SerializeField] private SpriteRenderer tabletop;
    [SerializeField] private Sprite portraitTabletop;
    [SerializeField] private Sprite landscapeTabletop;
    [Tooltip("底座入场后，木板后沿的世界坐标 Y。")]
    [SerializeField] private float tabletopSurfaceY = -3.28f;

    [Header("Top UI Layout")]
    [Tooltip("顶部 UI 在竖屏和横屏下的位置配置。")]
    public UiLayoutSettings topUiLayout = new UiLayoutSettings();

    [Header("Bottom UI Layout")]
    [Tooltip("底部 UI 在竖屏和横屏下的位置配置。")]
    public UiLayoutSettings bottomUiLayout = new UiLayoutSettings();
    [Tooltip("横屏时标题和按钮距各自屏幕侧边的宽度比例。")]
    [Range(0f, 0.5f)] public float landscapeSideInsetFraction;
    [Tooltip("按钮的竖屏尺寸；留空时使用场景尺寸。")]
    public Vector2 portraitButtonSize;
    [Tooltip("横屏按钮相对于竖屏按钮的尺寸倍率。")]
    [Min(0.1f)] public float landscapeButtonSizeMultiplier = 1f;

    [Header("Camera Layout")]
    [Tooltip("相机适配模式；Auto 会根据相机是否正交自动选择。")]
    public CameraAdaptMode cameraAdaptMode = CameraAdaptMode.Auto;
    [Tooltip("相机在竖屏和横屏下的视野/正交尺寸配置。")]
    public CameraLayoutSettings cameraLayout = new CameraLayoutSettings();

    [Header("Behavior")]
    [Tooltip("宽高比 >= 该值时判定为横屏，否则判定为竖屏")]
    [Min(0.01f)]
    public float landscapeAspectThreshold = 1f;
    [Tooltip("组件启用时是否立即应用一次当前布局。")]
    public bool applyOnEnable = true;
    [Tooltip("是否持续监听屏幕宽高变化，并在变化时重新应用布局。")]
    public bool keepWatchingResolution = true;

    private int lastScreenWidth = -1;
    private int lastScreenHeight = -1;
    private float lastCanvasWidth = -1f;
    private float tabletopHiddenY;
    private float tabletopEntryProgress;

    private void OnEnable()
    {
        if (applyOnEnable)
        {
            ApplyCurrentLayout(true);
        }
    }

    private void Update()
    {
        if (keepWatchingResolution)
        {
            ApplyCurrentLayout(false);
        }
    }

    [ContextMenu("Apply Current Layout")]
    public void ApplyCurrentLayout()
    {
        ApplyCurrentLayout(true);
    }

    private void ApplyCurrentLayout(bool force)
    {
        float canvasWidth = topUi != null && topUi.parent is RectTransform parent ? parent.rect.width : 0f;
        if (!force && lastScreenWidth == Screen.width && lastScreenHeight == Screen.height &&
            Mathf.Approximately(lastCanvasWidth, canvasWidth))
        {
            return;
        }

        lastScreenWidth = Screen.width;
        lastScreenHeight = Screen.height;
        lastCanvasWidth = canvasWidth;

        LayoutOrientation orientation = GetCurrentOrientation();
        ApplyUiLayout(topUi, topUiLayout, orientation, true);
        if (bottomUi != null && portraitButtonSize.x > 0f && portraitButtonSize.y > 0f)
            bottomUi.sizeDelta = orientation == LayoutOrientation.Landscape
                ? portraitButtonSize * landscapeButtonSizeMultiplier : portraitButtonSize;
        ApplyUiLayout(bottomUi, bottomUiLayout, orientation, false);
        ApplyCameraLayout(orientation);
        FitScenery();
    }

    private LayoutOrientation GetCurrentOrientation()
    {
        if (Screen.height <= 0)
        {
            return LayoutOrientation.Portrait;
        }

        float threshold = Mathf.Max(0.01f, landscapeAspectThreshold);
        float aspect = (float)Screen.width / Screen.height;
        return aspect >= threshold
            ? LayoutOrientation.Landscape
            : LayoutOrientation.Portrait;
    }

    private void ApplyUiLayout(
        RectTransform target,
        UiLayoutSettings settings,
        LayoutOrientation orientation,
        bool isTopUi)
    {
        if (target == null)
        {
            return;
        }

        bool landscape = orientation == LayoutOrientation.Landscape;
        Vector2 anchor = landscape
            ? new Vector2(isTopUi ? 0f : 1f, 0.5f)
            : new Vector2(0.5f, isTopUi ? 1f : 0f);
        target.anchorMin = anchor;
        target.anchorMax = anchor;
        // 横屏下载按钮跟随右边缘布局，脉冲动画围绕按钮中心缩放。
        target.pivot = landscape && !isTopUi ? new Vector2(0.5f, 0.5f) : anchor;

        Vector2 position = orientation == LayoutOrientation.Portrait
            ? settings.portraitAnchoredPosition
            : settings.landscapeAnchoredPosition;
        if (orientation == LayoutOrientation.Landscape && target.parent is RectTransform container)
            position.x += (isTopUi ? 1f : -1f) * container.rect.width * landscapeSideInsetFraction;
        target.anchoredPosition = position;

        float widthFraction = orientation == LayoutOrientation.Portrait
            ? settings.portraitWidthFraction
            : settings.landscapeWidthFraction;
        if (widthFraction > 0f && target.parent is RectTransform parent)
        {
            float width = parent.rect.width * widthFraction;
            if (settings.maxWidth > 0f)
            {
                width = Mathf.Min(width, settings.maxWidth);
            }
            target.sizeDelta = new Vector2(width, target.sizeDelta.y);
        }
    }

    private void ApplyCameraLayout(LayoutOrientation orientation)
    {
        if (targetCamera == null)
        {
            return;
        }

        CameraAdaptMode resolvedMode = cameraAdaptMode;
        if (resolvedMode == CameraAdaptMode.Auto)
        {
            resolvedMode = targetCamera.orthographic
                ? CameraAdaptMode.OrthographicSize
                : CameraAdaptMode.FieldOfView;
        }

        if (resolvedMode == CameraAdaptMode.OrthographicSize)
        {
            float orthographicSize = orientation == LayoutOrientation.Portrait
                ? cameraLayout.portraitOrthographicSize
                : cameraLayout.landscapeOrthographicSize;
            float minWorldWidth = orientation == LayoutOrientation.Portrait
                ? cameraLayout.portraitMinWorldWidth
                : cameraLayout.landscapeMinWorldWidth;

            targetCamera.orthographicSize = GetOrthographicSizeForMinWidth(orthographicSize, minWorldWidth);
            return;
        }

        targetCamera.fieldOfView = orientation == LayoutOrientation.Portrait
            ? cameraLayout.portraitFieldOfView
            : cameraLayout.landscapeFieldOfView;
    }

    public void SetTabletopEntryProgress(float progress)
    {
        tabletopEntryProgress = progress;
        if (tabletop == null)
        {
            return;
        }

        Vector3 position = tabletop.transform.position;
        position.y = Mathf.Lerp(tabletopHiddenY, tabletopSurfaceY, progress);
        tabletop.transform.position = position;
    }

    private void FitScenery()
    {
        if (targetCamera == null || !targetCamera.orthographic || Screen.height <= 0)
        {
            return;
        }

        float viewHeight = targetCamera.orthographicSize * 2f;
        float viewWidth = viewHeight * Screen.width / Screen.height;
        Vector3 cameraPosition = targetCamera.transform.position;
        bool wide = Screen.width >= Screen.height;

        if (backdrop != null)
        {
            backdrop.sprite = wide ? landscapeBackdrop : portraitBackdrop;
            FitSprite(backdrop, cameraPosition.x, cameraPosition.y, viewWidth, viewHeight);
        }

        if (tabletop != null)
        {
            tabletop.sprite = wide ? landscapeTabletop : portraitTabletop;
            Sprite sprite = tabletop.sprite;
            if (sprite != null)
            {
                // The sprite pivot marks the back edge of the wood where the snow meets it.
                float viewBottom = cameraPosition.y - viewHeight * 0.5f;
                Bounds bounds = sprite.bounds;
                float scaleY = (tabletopSurfaceY - viewBottom + 0.02f) / -bounds.min.y;
                // Keep the top edge below the camera even if the screen rotates during the intro.
                tabletopHiddenY = viewBottom - bounds.max.y * scaleY - 0.02f;
                FitSprite(tabletop, cameraPosition.x, tabletopSurfaceY, viewWidth, bounds.size.y * scaleY);
                SetTabletopEntryProgress(tabletopEntryProgress);
            }
        }
    }

    private static void FitSprite(SpriteRenderer renderer, float x, float y, float width, float height)
    {
        if (renderer.sprite == null)
        {
            return;
        }

        Vector3 size = renderer.sprite.bounds.size;
        Transform spriteTransform = renderer.transform;
        spriteTransform.position = new Vector3(x, y, spriteTransform.position.z);
        spriteTransform.localScale = new Vector3(width / size.x, height / size.y, 1f);
    }

    private float GetOrthographicSizeForMinWidth(float baseSize, float minWorldWidth)
    {
        if (minWorldWidth <= 0f || Screen.width <= 0 || Screen.height <= 0)
        {
            return baseSize;
        }

        float aspect = (float)Screen.width / Screen.height;
        if (aspect <= 0f)
        {
            return baseSize;
        }

        float sizeForWidth = minWorldWidth / (2f * aspect);
        return Mathf.Max(baseSize, sizeForWidth);
    }
}
