using Xilium.CefGlue;

namespace Robust.Client.WebView.Cef
{
    // Simple CEF client.
    internal sealed class RobustCefClient : BaseRobustCefClient
    {
        private readonly CefRenderHandler _renderHandler;
        private readonly CefRequestHandler _requestHandler;
        private readonly CefLoadHandler _loadHandler;
        private readonly CefLifeSpanHandler _lifeSpanHandler;

        internal RobustCefClient(CefRenderHandler handler, CefRequestHandler requestHandler, CefLoadHandler loadHandler,
            CefLifeSpanHandler lifeSpanHandler)
        {
            _renderHandler = handler;
            _requestHandler = requestHandler;
            _loadHandler = loadHandler;
            _lifeSpanHandler = lifeSpanHandler;
        }

        protected override CefRenderHandler GetRenderHandler() => _renderHandler;
        protected override CefRequestHandler GetRequestHandler() => _requestHandler;
        protected override CefLoadHandler GetLoadHandler() => _loadHandler;
        protected override CefLifeSpanHandler GetLifeSpanHandler() => _lifeSpanHandler;
    }
}
