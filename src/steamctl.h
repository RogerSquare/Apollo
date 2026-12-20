/**
 * @file src/steamctl.h
 * @brief A virtual Steam Controller fed by the streaming device (fork).
 *
 * visionOS does not hand the 2026 Steam Controller to apps as a game controller, and the
 * streaming protocol has no room for its trackpads, back grips and haptics. So a client that
 * talks to the controller itself (Pythia does, over Bluetooth) relays the controller's own
 * reports here, and this module presents them on a virtual HID device with the controller's
 * identity. Steam then treats it as the real controller on a cable: settings, queries and
 * haptics it sends are relayed back and answered by the controller itself.
 *
 * The virtual device comes from WinUHid, a user-mode driver (https://github.com/cgutman/WinUHid).
 * Without that driver and WinUHid.dll next to sunshine.exe nothing here does anything.
 *
 * The relay's datagrams share the audio port, so no port needs opening. Each carries a short
 * signature made with a key the client fetched over the paired HTTPS port (GET /steamcontroller).
 */
#pragma once

// standard includes
#include <cstddef>
#include <functional>
#include <optional>
#include <string>

namespace steamctl {
  /**
   * @brief Whether this PC can present a virtual Steam Controller.
   */
  bool available();

  /**
   * @brief Open the relay for a streaming device, replacing any relay that is open.
   * @param device_uuid The paired device, as its session knows it.
   * @return The key its datagrams must be signed with, as hex with the last byte first, or nothing when not available.
   */
  std::optional<std::string> open(const std::string &device_uuid);

  /**
   * @brief End the relay of this device and remove its virtual controller. No-op for others.
   */
  void close(const std::string &device_uuid);

  /**
   * @brief Whether a datagram that arrived on the audio port belongs to the relay.
   */
  bool is_ours(const char *data, std::size_t bytes);

  /// Sends one datagram back to where the last one came from. Must be callable from any thread.
  using send_fn = std::function<void(const std::string &datagram)>;

  /**
   * @brief Take a relay datagram.
   * @param send How to answer its sender. Kept until the next datagram replaces it.
   */
  void receive(const char *data, std::size_t bytes, send_fn send);
}  // namespace steamctl
