/**
 * @file src/steamctl.cpp
 * @brief Definitions for the virtual Steam Controller relay (fork). See steamctl.h.
 *
 * Datagram, both ways: "PYSC", a type byte, a 32-bit sequence number, the payload, then the
 * first 8 bytes of HMAC-SHA256 over everything before it. Numbers are big-endian.
 *
 *   from the device   0x01 INPUT   one input report: its id, then its bytes as the controller sent them
 *                     0x02 HELLO   1 byte: 1 when the device holds the controller, 0 when it lost it
 *                     0x03 ACK     request id (2)
 *                     0x04 REPLY   request id (2), 1 byte ok, the report
 *   to the device     0x10 STATE   1 byte: 1 when the virtual controller exists
 *                     0x11 SET     request id (2), a feature report to send to the controller
 *                     0x12 GET     request id (2), the report id to read back
 *                     0x13 WRITE   an output report (haptics); not acknowledged
 */
// standard includes
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string_view>
#include <thread>
#include <utility>

// lib includes
#include <openssl/crypto.h>
#include <openssl/evp.h>
#include <openssl/hmac.h>

// local includes
#include "crypto.h"
#include "logging.h"
#include "steamctl.h"
#include "utility.h"

#ifdef _WIN32
  #include <windows.h>
#endif

using namespace std::literals;

namespace steamctl {
  namespace {
    constexpr char MAGIC[4] = {'P', 'Y', 'S', 'C'};
    constexpr std::size_t HEAD_BYTES = 9;  // magic, type, sequence number
    constexpr std::size_t MAC_BYTES = 8;

    enum : std::uint8_t {
      T_INPUT = 0x01,
      T_HELLO = 0x02,
      T_ACK = 0x03,
      T_REPLY = 0x04,
      T_STATE = 0x10,
      T_SET = 0x11,
      T_GET = 0x12,
      T_WRITE = 0x13,
    };

    // The controller as it shows on a cable.
    constexpr std::uint16_t VENDOR_ID = 0x28DE;
    constexpr std::uint16_t PRODUCT_ID = 0x1302;
    constexpr std::uint16_t DEVICE_VERSION = 0x0404;
    const std::uint8_t REPORT_DESCRIPTOR[] = {
#include "steamctl_descriptor.inc"
    };

    // Bytes after the id of each input report the descriptor declares.
    const std::map<std::uint8_t, std::size_t> INPUT_SIZES = {{0x42, 53}, {0x43, 14}, {0x44, 5}, {0x45, 45}, {0x79, 1}, {0x7B, 12}};

    // Messages a host may send to the real controller: queries, and what Steam sets every time
    // it connects. Everything else is refused: factory reset, serial number, pairing, radio and
    // dongle records, firmware and audio updates, calibration.
    const std::set<std::uint8_t> ALLOWED_MESSAGES = {
      0x81,  // clear digital mappings
      0x83,  // get attributes
      0x87,  // set settings
      0x89,  // get settings
      0x8B,  // get settings maximums
      0x8C,  // get settings defaults
      0x8D,  // set controller mode
      0x8E,  // load default settings
      0x8F,  // haptic pulse
      0x9F,  // turn off controller
      0xA1,  // get device info
      0xAA,  // get trackpad calibration
      0xAB,  // get trackpad factory calibration
      0xAE,  // get string attribute
      0xB4,  // get wireless state
      0xB6,  // play audio
      0xBA,  // get chip id
      0xC1,  // set audio mapping
      0xC4,  // get connected slots
      0xDC,  // unnamed; Steam sends it at every connect
      0xE2,  // unnamed; Steam sends it at every connect
    };

#ifdef _WIN32
    // The parts of WinUHid.h used here (https://github.com/cgutman/WinUHid, MIT).
    enum : int {
      EVENT_GET_FEATURE = 0x1,
      EVENT_SET_FEATURE = 0x2,
      EVENT_WRITE_REPORT = 0x4,
    };

  #pragma pack(push, 1)
    struct uhid_config_t {
      int SupportedEvents;
      USHORT VendorID;
      USHORT ProductID;
      USHORT VersionNumber;
      USHORT ReportDescriptorLength;
      LPCVOID ReportDescriptor;
      GUID ContainerId;
      PCWSTR InstanceID;
      PCWSTR HardwareIDs;
      UINT ReadReportPeriodUs;
    };

    struct uhid_event_t {
      int Type;
      ULONG RequestId;
      UCHAR ReportId;
      ULONG DataLength;
      UCHAR Data[1];  // present for set and write events only
    };
  #pragma pack(pop)

    struct uhid_t {
      HMODULE dll = nullptr;
      DWORD (*GetDriverInterfaceVersion)() = nullptr;
      void *(*CreateDevice)(const uhid_config_t *) = nullptr;
      BOOL (*SubmitInputReport)(void *, LPCVOID, DWORD) = nullptr;
      BOOL (*StartDevice)(void *, void *, void *) = nullptr;
      const uhid_event_t *(*PollEvent)(void *, DWORD) = nullptr;
      void (*CompleteWriteEvent)(void *, const uhid_event_t *, BOOL) = nullptr;
      void (*CompleteReadEvent)(void *, const uhid_event_t *, LPCVOID, DWORD) = nullptr;
      void (*StopDevice)(void *) = nullptr;
      void (*DestroyDevice)(void *) = nullptr;
      bool loaded = false;
    };

    template<class F>
    bool bind(HMODULE dll, const char *name, F &target) {
      target = reinterpret_cast<F>(reinterpret_cast<void *>(GetProcAddress(dll, name)));
      return target != nullptr;
    }

    uhid_t load_uhid() {
      uhid_t lib;
      wchar_t path[MAX_PATH];
      auto length = GetModuleFileNameW(nullptr, path, MAX_PATH);
      while (length > 0 && path[length - 1] != L'\\') {
        --length;
      }
      std::wstring file {path, length};
      file += L"WinUHid.dll";

      lib.dll = LoadLibraryW(file.c_str());
      if (!lib.dll) {
        BOOST_LOG(info) << "Virtual Steam Controller: WinUHid.dll is not next to the program, so it is off"sv;
        return lib;
      }
      lib.loaded = bind(lib.dll, "WinUHidGetDriverInterfaceVersion", lib.GetDriverInterfaceVersion) &&
                   bind(lib.dll, "WinUHidCreateDevice", lib.CreateDevice) &&
                   bind(lib.dll, "WinUHidSubmitInputReport", lib.SubmitInputReport) &&
                   bind(lib.dll, "WinUHidStartDevice", lib.StartDevice) &&
                   bind(lib.dll, "WinUHidPollEvent", lib.PollEvent) &&
                   bind(lib.dll, "WinUHidCompleteWriteEvent", lib.CompleteWriteEvent) &&
                   bind(lib.dll, "WinUHidCompleteReadEvent", lib.CompleteReadEvent) &&
                   bind(lib.dll, "WinUHidStopDevice", lib.StopDevice) &&
                   bind(lib.dll, "WinUHidDestroyDevice", lib.DestroyDevice);
      if (!lib.loaded) {
        BOOST_LOG(warning) << "Virtual Steam Controller: WinUHid.dll lacks a function this build needs"sv;
      }
      return lib;
    }

    uhid_t &uhid() {
      static uhid_t lib = load_uhid();
      return lib;
    }
#endif

    struct link_t {
      std::string device_uuid;
      std::string key;

      std::mutex send_mutex;
      send_fn send;
      std::atomic<std::uint32_t> sequence_out {0};
      std::atomic<std::int64_t> last_heard {0};  // steady clock, milliseconds

      std::uint32_t last_input_sequence = 0;
      std::uint32_t last_hello_sequence = 0;
      bool input_logged = false;

      // What went through, for one line when the controller is taken away.
      std::atomic<std::uint64_t> reports_in {0};
      std::atomic<std::uint64_t> requests_served {0};
      std::atomic<std::uint64_t> haptics_out {0};
      std::atomic<int> failed_checks {0};

      // The virtual device and the thread that serves what Steam asks of it.
      std::mutex device_mutex;
      void *device = nullptr;
      std::thread worker;
      std::atomic<bool> stop {false};

      // The one request the worker is waiting on.
      std::mutex wait_mutex;
      std::condition_variable wait_cv;
      std::uint16_t wait_id = 0;
      bool wait_done = true;
      bool wait_ok = false;
      std::string wait_data;
      std::uint16_t next_request = 1;

      std::map<std::uint8_t, int> refused;
    };

    std::mutex link_mutex;
    std::shared_ptr<link_t> current_link;

    std::int64_t now_ms() {
      return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    }

    std::array<std::uint8_t, MAC_BYTES> signature(const std::string &key, const char *data, std::size_t bytes) {
      unsigned char full[EVP_MAX_MD_SIZE];
      unsigned int length = 0;
      HMAC(EVP_sha256(), key.data(), (int) key.size(), (const unsigned char *) data, bytes, full, &length);
      std::array<std::uint8_t, MAC_BYTES> out;
      std::memcpy(out.data(), full, MAC_BYTES);
      return out;
    }

    std::string build(link_t &link, std::uint8_t type, std::string_view payload) {
      std::string datagram;
      datagram.reserve(HEAD_BYTES + payload.size() + MAC_BYTES);
      datagram.append(MAGIC, sizeof(MAGIC));
      datagram.push_back((char) type);
      auto sequence = ++link.sequence_out;
      for (int shift = 24; shift >= 0; shift -= 8) {
        datagram.push_back((char) ((sequence >> shift) & 0xFF));
      }
      datagram.append(payload);
      auto mac = signature(link.key, datagram.data(), datagram.size());
      datagram.append((const char *) mac.data(), mac.size());
      return datagram;
    }

    void transmit(link_t &link, const std::string &datagram) {
      send_fn send;
      {
        std::lock_guard lock {link.send_mutex};
        send = link.send;
      }
      if (send) {
        send(datagram);
      }
    }

#ifdef _WIN32
    /**
     * @brief Send a request to the device and wait for its answer, sending again until it comes.
     * @param reply Filled with the report for a GET. May be null.
     * @return true when the device acknowledged (SET) or answered ok (GET).
     */
    bool request(link_t &link, std::uint8_t type, std::string_view body, std::string *reply, std::chrono::milliseconds limit) {
      auto id = link.next_request++;
      std::string payload;
      payload.push_back((char) (id >> 8));
      payload.push_back((char) (id & 0xFF));
      payload.append(body);
      auto datagram = build(link, type, payload);

      std::unique_lock lock {link.wait_mutex};
      link.wait_id = id;
      link.wait_done = false;
      link.wait_ok = false;
      link.wait_data.clear();
      auto deadline = std::chrono::steady_clock::now() + limit;
      while (!link.wait_done && !link.stop && std::chrono::steady_clock::now() < deadline) {
        lock.unlock();
        transmit(link, datagram);
        lock.lock();
        link.wait_cv.wait_for(lock, 30ms, [&]() {
          return link.wait_done;
        });
      }
      auto ok = link.wait_done && link.wait_ok;
      link.wait_done = true;
      if (ok && reply) {
        *reply = std::move(link.wait_data);
      }
      return ok;
    }

    void serve(std::shared_ptr<link_t> link) {
      auto &lib = uhid();
      auto device = link->device;
      BOOST_LOG(info) << "Virtual Steam Controller: created"sv;

      while (!link->stop) {
        // A device that stopped talking has lost the controller, or gone: take it away, so Steam
        // does not keep a controller nobody holds.
        if (now_ms() - link->last_heard > 3000) {
          BOOST_LOG(info) << "Virtual Steam Controller: the streaming device went quiet"sv;
          break;
        }

        auto event = lib.PollEvent(device, 200);
        if (!event) {
          continue;
        }

        switch (event->Type) {
          case EVENT_SET_FEATURE:
            {
              std::string_view data {(const char *) event->Data, event->DataLength};
              auto message = data.size() > 1 ? (std::uint8_t) data[1] : (std::uint8_t) 0;
              if (!ALLOWED_MESSAGES.contains(message)) {
                if (link->refused[message]++ < 3) {
                  BOOST_LOG(warning) << "Virtual Steam Controller: refused message 0x"sv << util::hex(message).to_string_view() << " to the controller (not on the allow list)"sv;
                }
                lib.CompleteWriteEvent(device, event, FALSE);
                break;
              }
              auto ok = request(*link, T_SET, data, nullptr, 800ms);
              lib.CompleteWriteEvent(device, event, ok ? TRUE : FALSE);
              ++link->requests_served;
              break;
            }
          case EVENT_GET_FEATURE:
            {
              char body[1] = {(char) event->ReportId};
              std::string answer;
              if (request(*link, T_GET, {body, 1}, &answer, 2000ms) && !answer.empty()) {
                lib.CompleteReadEvent(device, event, answer.data(), (DWORD) answer.size());
              } else {
                lib.CompleteReadEvent(device, event, nullptr, 0);
              }
              ++link->requests_served;
              break;
            }
          case EVENT_WRITE_REPORT:
            // Haptics. Many a second while a trackpad is touched, and one lost does not matter.
            transmit(*link, build(*link, T_WRITE, {(const char *) event->Data, event->DataLength}));
            lib.CompleteWriteEvent(device, event, TRUE);
            ++link->haptics_out;
            break;
          default:
            lib.CompleteReadEvent(device, event, nullptr, 0);
            break;
        }
      }

      {
        std::lock_guard lock {link->device_mutex};
        link->device = nullptr;
      }
      lib.StopDevice(device);
      lib.DestroyDevice(device);
      BOOST_LOG(info) << "Virtual Steam Controller: removed after "sv << link->reports_in.exchange(0) << " reports in, "sv
                      << link->requests_served.exchange(0) << " requests from Steam answered, "sv
                      << link->haptics_out.exchange(0) << " haptics commands passed on"sv;
    }

    /// Makes the virtual controller if it is not there. Called on the receiving thread.
    bool ensure_device(const std::shared_ptr<link_t> &link) {
      {
        std::lock_guard lock {link->device_mutex};
        if (link->device) {
          return true;
        }
      }
      // The last one's thread ends by itself once its device is gone.
      if (link->worker.joinable()) {
        link->worker.join();
      }

      auto &lib = uhid();
      uhid_config_t config {};
      config.SupportedEvents = EVENT_GET_FEATURE | EVENT_SET_FEATURE | EVENT_WRITE_REPORT;
      config.VendorID = VENDOR_ID;
      config.ProductID = PRODUCT_ID;
      config.VersionNumber = DEVICE_VERSION;
      config.ReportDescriptorLength = (USHORT) sizeof(REPORT_DESCRIPTOR);
      config.ReportDescriptor = REPORT_DESCRIPTOR;
      config.InstanceID = L"PYTHIA1";

      auto device = lib.CreateDevice(&config);
      if (!device) {
        BOOST_LOG(error) << "Virtual Steam Controller: could not create the device, error "sv << GetLastError();
        return false;
      }
      if (!lib.StartDevice(device, nullptr, nullptr)) {
        BOOST_LOG(error) << "Virtual Steam Controller: could not start the device, error "sv << GetLastError();
        lib.DestroyDevice(device);
        return false;
      }
      {
        std::lock_guard lock {link->device_mutex};
        link->device = device;
      }
      link->stop = false;
      link->worker = std::thread {serve, link};
      return true;
    }

    void submit_input(link_t &link, std::string_view report) {
      if (report.empty()) {
        return;
      }
      // Reports go to Steam as the streaming device sends them: it is the one that knows what
      // the controller gave it, and it may dress a Bluetooth report as the cable's or not. (This
      // used to turn the Bluetooth state report, 0x45, into the cable's 0x42 with zeros where
      // the cable carries the controller's orientation; the owner found the trackpads "very
      // weird" that way.)
      auto id = (std::uint8_t) report[0];
      auto size = INPUT_SIZES.find(id);
      if (size == INPUT_SIZES.end()) {
        return;
      }
      std::array<char, 64> out {};
      out[0] = (char) id;
      std::memcpy(out.data() + 1, report.data() + 1, std::min(report.size() - 1, size->second));

      std::lock_guard lock {link.device_mutex};
      if (!link.device) {
        return;
      }
      uhid().SubmitInputReport(link.device, out.data(), (DWORD) (size->second + 1));
      ++link.reports_in;
      if (!link.input_logged) {
        link.input_logged = true;
        BOOST_LOG(info) << "Virtual Steam Controller: input is arriving (report 0x"sv << util::hex((std::uint8_t) report[0]).to_string_view() << ", "sv << report.size() << " bytes)"sv;
      }
    }

    void end_device(link_t &link, bool wait) {
      link.stop = true;
      link.wait_cv.notify_all();
      if (wait && link.worker.joinable()) {
        link.worker.join();
      }
    }
#endif
  }  // namespace

  bool available() {
#ifdef _WIN32
    auto &lib = uhid();
    return lib.loaded && lib.GetDriverInterfaceVersion() != 0;
#else
    return false;
#endif
  }

  std::optional<std::string> open(const std::string &device_uuid) {
#ifdef _WIN32
    if (!available()) {
      return std::nullopt;
    }
    auto link = std::make_shared<link_t>();
    link->device_uuid = device_uuid;
    link->key = crypto::rand(32);
    link->last_heard = now_ms();

    std::shared_ptr<link_t> old;
    {
      std::lock_guard lock {link_mutex};
      old = std::exchange(current_link, link);
    }
    if (old) {
      end_device(*old, true);
    }
    BOOST_LOG(info) << "Virtual Steam Controller: relay opened for a streaming device"sv;
    // Written last byte first, util::hex_vec's own order: clients read it that way round.
    return util::hex_vec(link->key);
#else
    return std::nullopt;
#endif
  }

  void close(const std::string &device_uuid) {
#ifdef _WIN32
    std::shared_ptr<link_t> link;
    {
      std::lock_guard lock {link_mutex};
      if (!current_link || current_link->device_uuid != device_uuid) {
        return;
      }
      link = std::exchange(current_link, nullptr);
    }
    end_device(*link, true);
    BOOST_LOG(info) << "Virtual Steam Controller: relay closed"sv;
#endif
  }

  bool is_ours(const char *data, std::size_t bytes) {
    return bytes >= HEAD_BYTES + MAC_BYTES && std::memcmp(data, MAGIC, sizeof(MAGIC)) == 0;
  }

  void receive(const char *data, std::size_t bytes, send_fn send) {
#ifdef _WIN32
    std::shared_ptr<link_t> link;
    {
      std::lock_guard lock {link_mutex};
      link = current_link;
    }
    if (!link || !is_ours(data, bytes)) {
      return;
    }

    auto signed_bytes = bytes - MAC_BYTES;
    auto mac = signature(link->key, data, signed_bytes);
    if (CRYPTO_memcmp(mac.data(), data + signed_bytes, MAC_BYTES) != 0) {
      // Dropped without a word, this cost a whole test once (the device had the key's bytes in
      // the wrong order). Say so, a few times for each stream.
      if (link->failed_checks++ < 3) {
        BOOST_LOG(warning) << "Virtual Steam Controller: a datagram's signature does not match this stream's key; dropped"sv;
      }
      return;
    }

    auto type = (std::uint8_t) data[4];
    std::uint32_t sequence = 0;
    for (int i = 0; i < 4; ++i) {
      sequence = (sequence << 8) | (std::uint8_t) data[5 + i];
    }
    std::string_view payload {data + HEAD_BYTES, signed_bytes - HEAD_BYTES};

    {
      std::lock_guard lock {link->send_mutex};
      link->send = std::move(send);
    }
    link->last_heard = now_ms();

    switch (type) {
      case T_INPUT:
        // Only ever forward: a datagram that arrives late, or is played back, is dropped.
        if (sequence <= link->last_input_sequence) {
          return;
        }
        link->last_input_sequence = sequence;
        submit_input(*link, payload);
        break;
      case T_HELLO:
        {
          if (sequence <= link->last_hello_sequence || payload.empty()) {
            return;
          }
          link->last_hello_sequence = sequence;
          bool up = false;
          if (payload[0]) {
            up = ensure_device(link);
          } else {
            end_device(*link, false);
          }
          char state[1] = {(char) (up ? 1 : 0)};
          transmit(*link, build(*link, T_STATE, {state, 1}));
          break;
        }
      case T_ACK:
      case T_REPLY:
        {
          if (payload.size() < 2) {
            return;
          }
          auto id = (std::uint16_t) (((std::uint8_t) payload[0] << 8) | (std::uint8_t) payload[1]);
          std::lock_guard lock {link->wait_mutex};
          if (link->wait_done || id != link->wait_id) {
            return;
          }
          if (type == T_ACK) {
            link->wait_ok = true;
          } else {
            link->wait_ok = payload.size() > 3 && payload[2] != 0;
            link->wait_data.assign(payload.substr(std::min<std::size_t>(3, payload.size())));
          }
          link->wait_done = true;
          link->wait_cv.notify_all();
          break;
        }
      default:
        break;
    }
#endif
  }
}  // namespace steamctl
