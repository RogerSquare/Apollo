/**
 * @file src/stream.h
 * @brief Declarations for the streaming protocols.
 */
#pragma once

// standard includes
#include <utility>

// lib includes
#include <boost/asio.hpp>

// local includes
#include "audio.h"
#include "crypto.h"
#include "video.h"

namespace stream {
  constexpr auto VIDEO_STREAM_PORT = 9;
  constexpr auto CONTROL_PORT = 10;
  constexpr auto AUDIO_STREAM_PORT = 11;

  struct session_t;

  struct config_t {
    audio::config_t audio;
    video::config_t monitor;

    int packetsize;
    int minRequiredFecPackets;
    int mlFeatureFlags;
    int controlProtocolType;
    int audioQosType;
    int videoQosType;

    uint32_t encryptionFlagsEnabled;

    std::optional<int> gcmap;
  };

  namespace session {
    enum class state_e : int {
      STOPPED,  ///< The session is stopped
      STOPPING,  ///< The session is stopping
      STARTING,  ///< The session is starting
      RUNNING,  ///< The session is running
    };

    /**
     * @brief Read-only snapshot of a session for status APIs (fork).
     */
    struct info_t {
      std::string device_uuid;
      std::string device_name;
      std::string address;
      int width;
      int height;
      int framerate;
      int bitrate_kbps;
      int video_format;  ///< 0 - H.264, 1 - HEVC, 2 - AV1
      bool hdr;  ///< Client requested 10-bit (HDR-capable) encoding
      state_e state;
      std::chrono::system_clock::time_point started_at;
    };

    std::shared_ptr<session_t> alloc(config_t &config, rtsp_stream::launch_session_t &launch_session);
    std::string uuid(const session_t& session);
    info_t snapshot(const session_t &session);
    bool uuid_match(const session_t& session, const std::string_view& uuid);
    bool update_device_info(session_t& session, const std::string& name, const crypto::PERM& newPerm);
    /**
     * @brief Ask a running session's encoder for a new video data rate (fork).
     * @param client_kbps The rate the client wants for the whole stream, as it would give at launch.
     * @return The rate handed to the encoder in kbps, after the same allowances a launch makes.
     */
    int set_bitrate(session_t &session, int client_kbps);
    int start(session_t &session, const std::string &addr_string);
    void stop(session_t &session);
    void graceful_stop(session_t& session);
    void join(session_t &session);
    state_e state(session_t &session);
    inline bool send(session_t& session, const std::string_view &payload);
  }  // namespace session
}  // namespace stream
