using UnityEngine;
using UnityEngine.UI;

namespace AutonomousIcarus.UI
{
    /// <summary>
    /// Transparent uGUI Canvas + GraphicRaycaster + Image synced to the IMGUI window rect every LateUpdate.
    /// Blocks Unity's EventSystem raycasts so clicking or dragging the IMGUI mod panel never clicks through
    /// to background DSP uGUI windows.
    /// </summary>
    public sealed class ImguiRaycastBlocker
    {
        private const int BlockerSortingOrder = 32000;

        private GameObject _canvasObject;
        private RectTransform _imageRect;
        private bool _isActive;

        public void Sync(bool visible, Rect imguiWindowRect)
        {
            if (!visible)
            {
                Hide();
                return;
            }

            EnsureCreated();
            if (_canvasObject == null || _imageRect == null)
            {
                return;
            }

            if (!_isActive)
            {
                _canvasObject.SetActive(true);
                _isActive = true;
            }

            // Flip Y: IMGUI uses top-down coordinates; uGUI ScreenSpaceOverlay uses bottom-up coordinates.
            float flippedY = Screen.height - imguiWindowRect.y - imguiWindowRect.height;
            _imageRect.anchoredPosition = new Vector2(imguiWindowRect.x, flippedY);
            _imageRect.sizeDelta = new Vector2(imguiWindowRect.width, imguiWindowRect.height);
        }

        public void Hide()
        {
            if (_canvasObject != null && _isActive)
            {
                _canvasObject.SetActive(false);
                _isActive = false;
            }
        }

        public void Destroy()
        {
            if (_canvasObject != null)
            {
                Object.Destroy(_canvasObject);
                _canvasObject = null;
                _imageRect = null;
                _isActive = false;
            }
        }

        private void EnsureCreated()
        {
            if (_canvasObject != null)
            {
                return;
            }

            _canvasObject = new GameObject("AutonomousIcarus_RaycastBlocker");
            Object.DontDestroyOnLoad(_canvasObject);

            Canvas canvas = _canvasObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = BlockerSortingOrder;

            _canvasObject.AddComponent<GraphicRaycaster>();

            var imageObj = new GameObject("BlockerImage");
            imageObj.transform.SetParent(_canvasObject.transform, false);

            _imageRect = imageObj.AddComponent<RectTransform>();
            _imageRect.anchorMin = Vector2.zero;
            _imageRect.anchorMax = Vector2.zero;
            _imageRect.pivot = Vector2.zero;

            Image img = imageObj.AddComponent<Image>();
            img.color = new Color(0f, 0f, 0f, 0f);
            img.raycastTarget = true;

            _canvasObject.SetActive(false);
            _isActive = false;
        }
    }
}
