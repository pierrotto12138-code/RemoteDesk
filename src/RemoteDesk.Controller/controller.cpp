#include <controller_session.h>
#include <libyuv/convert_argb.h>
#include <memory>
#include <utility>

// The managed session worker owns this handle and all borrowed frame pointers.
struct Controller {
    crossdesk::ControllerSession session;
    crossdesk::DecodedFrame frame;
    std::vector<uint8_t> pixels;
};

#define RD_API extern "C" __declspec(dllexport)

RD_API Controller* rd_open(const char* device, const char* password,
                           const char* logs, const char* server, int port) noexcept {
    try {
        if (!device || !password || !logs || !server) return nullptr;
        auto handle = std::make_unique<Controller>();
        crossdesk::SessionOptions options;
        if (*server) options.host = server;
        options.port = port;
        options.fps = 30;
        options.log_directory = logs;
        handle->session.Connect(std::move(options), device, password);
        handle->session.SetControl(true);
        return handle.release();
    } catch (...) { return nullptr; }
}

// 0 = signaling, 1 = waiting for a frame, 2 = frame ready, negative = terminal.
RD_API int rd_poll(Controller* handle, const uint8_t** pixels, int* width, int* height) noexcept {
    try {
        if (!handle || !pixels || !width || !height) return -1;
        *pixels = nullptr;
        *width = *height = 0;
        auto& session = handle->session;
        session.Tick();
        if (session.Finished()) {
            const auto reason = session.Status().value("error", std::string{});
            if (reason == "incorrect_password") return -2;
            if (reason == "device_not_found" || reason == "device_offline_or_unavailable") return -3;
            if (reason == "signaling_timeout" || reason == "connection_timeout") return -4;
            if (reason == "remote_disconnected") return -5;
            if (reason == "tls_certificate_error") return -6;
            if (reason == "cli_identity_not_supported") return -8;
            return -1;
        }
        if (!session.Connected()) return 0;
        auto frame = session.TakeFrame(&handle->frame);
        if (!frame) return 1;
        handle->frame = std::move(*frame);
        const auto& image = handle->frame;
        const size_t plane = size_t(image.width) * image.height;
        if (!plane || plane > 16777216 || image.nv12.size() != plane * 3 / 2) return -1;
        handle->pixels.resize(plane * 4);
        if (libyuv::NV12ToARGB(image.nv12.data(), image.width, image.nv12.data() + plane,
                              image.width, handle->pixels.data(), image.width * 4,
                              image.width, image.height) != 0) return -1;
        *width = image.width;
        *height = image.height;
        *pixels = handle->pixels.data();
        return 2;
    } catch (...) { return -1; }
}

RD_API int rd_key(Controller* h, int key, int down) noexcept {
    try { return h && h->session.Key(key, down != 0); } catch (...) { return 0; }
}
RD_API int rd_pointer(Controller* h, float x, float y, int flag, int wheel) noexcept {
    try { return h && h->session.Pointer(x, y, flag, wheel); } catch (...) { return 0; }
}
RD_API void rd_release(Controller* h) noexcept {
    try { if (h) h->session.ReleaseInput(); } catch (...) {}
}
RD_API void rd_close(Controller* h) noexcept { delete h; }
