/**
 * @file src/vr_session.cpp
 * @brief Definitions for what the host knows and keeps about VR (fork).
 */
// class header include
#include "vr_session.h"

// standard includes
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <ctime>
#include <fstream>
#include <mutex>
#include <sstream>
#include <thread>
#include <utility>

#ifdef _WIN32
  #include <Windows.h>
#endif

using namespace std::literals;

namespace vr_session {

  namespace {
    constexpr std::array turns {"pitch"sv, "yaw"sv, "roll"sv};
    constexpr std::array shifts {"x"sv, "y"sv, "z"sv};
    constexpr std::size_t most_requests = 8;

    double *field(hold_t &hold, std::string_view name) {
      if (name == "pitch") {
        return &hold.pitch;
      }
      if (name == "yaw") {
        return &hold.yaw;
      }
      if (name == "roll") {
        return &hold.roll;
      }
      if (name == "x") {
        return &hold.x;
      }
      if (name == "y") {
        return &hold.y;
      }
      if (name == "z") {
        return &hold.z;
      }
      return nullptr;
    }

    double value_of(const hold_t &hold, std::string_view name) {
      auto copy = hold;
      const auto *found = field(copy, name);
      return found ? *found : 0;
    }

    /// A number as text, short and the same on every PC: four places, as the headset sends them.
    std::string number(double value) {
      char text[48];
      std::snprintf(text, sizeof(text), "%.4f", value == 0 ? 0.0 : value);
      return text;
    }

    std::optional<double> number_from(const std::string &text) {
      try {
        std::size_t used = 0;
        const double value = std::stod(text, &used);
        if (used == 0 || !std::isfinite(value)) {
          return std::nullopt;
        }
        return value;
      } catch (std::exception &) {
        return std::nullopt;
      }
    }

    nlohmann::json hold_json(const hold_t &hold) {
      return {{"pitch", hold.pitch}, {"yaw", hold.yaw}, {"roll", hold.roll}, {"x", hold.x}, {"y", hold.y}, {"z", hold.z}};
    }

    /// Reads a hold out of JSON, each number kept within limits. Anything that is not a number counts as 0.
    hold_t hold_from(const nlohmann::json &tree) {
      hold_t hold;
      if (!tree.is_object()) {
        return hold;
      }
      for (const auto &names : {turns, shifts}) {
        for (auto name : names) {
          const auto found = tree.find(std::string {name});
          if (found != tree.end() && found->is_number()) {
            *field(hold, name) = within_limits(name, found->get<double>());
          }
        }
      }
      return hold;
    }

    nlohmann::json hands_json(const hands_t &hands) {
      nlohmann::json tree;
      tree["right"] = hold_json(hands.right);
      tree["left"] = hands.left ? hold_json(*hands.left) : nlohmann::json(nullptr);
      return tree;
    }

    hands_t hands_from(const nlohmann::json &tree) {
      hands_t hands;
      if (!tree.is_object()) {
        return hands;
      }
      if (tree.contains("right")) {
        hands.right = hold_from(tree["right"]);
      }
      if (tree.contains("left") && tree["left"].is_object()) {
        hands.left = hold_from(tree["left"]);
      }
      return hands;
    }

    /// A hold's name: the default's, or a Steam app id written as a plain number.
    bool is_hold_key(const std::string &key) {
      if (key == default_hold) {
        return true;
      }
      return !key.empty() && key.size() <= 10 && key[0] != '0' && std::all_of(key.begin(), key.end(), [](char c) {
        return c >= '0' && c <= '9';
      });
    }

    std::string text_of(const nlohmann::json &tree, const char *name) {
      const auto found = tree.find(name);
      return found != tree.end() && found->is_string() ? found->get<std::string>() : std::string {};
    }
  }  // namespace

  double within_limits(std::string_view name, double value) {
    if (!std::isfinite(value)) {
      return 0;
    }
    // A tilt of a quarter turn or more has no single answer for the other two turns.
    const double most = name == "pitch" ? 89.0 : (name == "yaw" || name == "roll") ? 180.0 :
                                                                                     0.15;
    return std::clamp(value, -most, most);
  }

  bool is_glove(std::string_view word) {
    return word == "grip" || word == "fingers" || word == "hidden";
  }

  bool is_grip(std::string_view word) {
    return word == "middle" || word == "fist" || word == "none";
  }

  bool is_input(std::string_view word) {
    return word == "auto" || word == "hands" || word == "controllers";
  }

  bool is_controller_like(std::string_view word) {
    return word == "sense" || word == "touch";
  }

  nlohmann::json store_t::saved() const {
    nlohmann::json tree;
    tree["kit"] = kit;
    tree["address"] = address;
    tree["glove"] = glove;
    tree["grip"] = grip;
    tree["input"] = input;
    tree["controller_like"] = controller_like;
    tree["openxr_switch"] = openxr_switch;
    // Kept on disk so that a host that was restarted in the middle of a session still knows
    // what to put back.
    tree["openxr_before"] = openxr_before;
    tree["openxr_set"] = openxr_set;
    auto &kept = tree["holds"] = nlohmann::json::object();
    for (const auto &[key, hands] : holds) {
      kept[key] = hands_json(hands);
    }
    return tree;
  }

  void store_t::load(const nlohmann::json &tree) {
    if (!tree.is_object()) {
      return;
    }
    if (tree.contains("kit") && tree["kit"].is_string()) {
      kit = tree["kit"].get<std::string>();
    }
    if (tree.contains("address") && tree["address"].is_string()) {
      address = tree["address"].get<std::string>();
    }
    if (const auto word = text_of(tree, "glove"); is_glove(word)) {
      glove = word;
    }
    if (const auto word = text_of(tree, "grip"); is_grip(word)) {
      grip = word;
    }
    if (const auto word = text_of(tree, "input"); is_input(word)) {
      input = word;
    }
    if (const auto word = text_of(tree, "controller_like"); is_controller_like(word)) {
      controller_like = word;
    }
    if (tree.contains("openxr_switch") && tree["openxr_switch"].is_boolean()) {
      openxr_switch = tree["openxr_switch"].get<bool>();
    }
    openxr_before = text_of(tree, "openxr_before");
    openxr_set = text_of(tree, "openxr_set");
    if (tree.contains("holds") && tree["holds"].is_object()) {
      holds.clear();
      for (const auto &[key, hands] : tree["holds"].items()) {
        if (is_hold_key(key)) {
          holds[key] = hands_from(hands);
        }
      }
    }
  }

  bool store_t::companion_alive(std::int64_t now) const {
    return synced_at != 0 && now - synced_at <= companion_alive_seconds;
  }

  int store_t::session_app(std::int64_t now) const {
    if (!companion_alive(now)) {
      return 0;
    }
    const auto stage = text_of(state, "stage");
    if (stage.empty() || stage == "idle" || stage == "failed") {
      return 0;
    }
    const auto found = state.find("appid");
    return found != state.end() && found->is_number_integer() ? found->get<int>() : 0;
  }

  bool store_t::session_active(std::int64_t now) const {
    if (!companion_alive(now)) {
      return false;
    }
    const auto stage = text_of(state, "stage");
    return !stage.empty() && stage != "idle" && stage != "failed";
  }

  std::string store_t::steamvr_openxr() const {
    return text_of(pc, "steamvr_openxr");
  }

  std::string store_t::openxr_wanted(const std::string &current, const std::string &steamvr, std::int64_t now) {
    if (session_active(now)) {
      if (!openxr_switch || steamvr.empty() || current == steamvr) {
      return {};
      }
      // What was there before the first change is what goes back, however often this is asked.
      if (openxr_before.empty()) {
        openxr_before = current;
      }
      openxr_set = steamvr;
      return steamvr;
    }
    // No session (or nobody to say there is one): put back what was changed, once. Only from
    // what it was changed to: if something else has changed it since, that is not ours to undo.
    if (openxr_before.empty() || !companion_alive(now)) {
      return {};
    }
    const auto back = current == openxr_set ? openxr_before : std::string {};
    openxr_before.clear();
    openxr_set.clear();
    return back;
  }

  std::string store_t::openxr_abandoned(const std::string &current, std::int64_t now) {
    if (openxr_before.empty() || synced_at == 0 || now - synced_at < companion_gone_seconds) {
      return {};
    }
    const auto back = current == openxr_set ? openxr_before : std::string {};
    openxr_before.clear();
    openxr_set.clear();
    return back;
  }

  bool store_t::controllers_in_use() const {
    if (input == "controllers") {
      return true;
    }
    return input == "auto" && controllers_seen > 0;
  }

  std::string store_t::hold_key(int app_id) const {
    const auto own = std::to_string(app_id);
    return app_id > 0 && holds.contains(own) ? own : std::string {default_hold};
  }

  hands_t store_t::hold_for(int app_id) const {
    const auto found = holds.find(hold_key(app_id));
    return found == holds.end() ? hands_t {} : found->second;
  }

  nlohmann::json store_t::sync(const nlohmann::json &body, std::int64_t now) {
    if (body.is_object()) {
      if (body.contains("state") && body["state"].is_object()) {
        state = body["state"];
      }
      if (body.contains("pc") && body["pc"].is_object()) {
        pc = body["pc"];
      }
    }
    synced_at = now;
    // What a headset said about its controllers was about the session it was playing. Once that
    // is over (and no new one has just been asked for), the next one starts from hands.
    if (!session_active(now) && (asked_at == 0 || now - asked_at > asked_seconds)) {
      controllers_seen = 0;
    }

    nlohmann::json answer;
    answer["status"] = true;
    answer["requests"] = std::exchange(requests, {});
    answer["settings"] = {{"kit", kit}, {"address", address}, {"openxr_switch", openxr_switch}};
    return answer;
  }

  std::string store_t::cannot_start(std::int64_t now) const {
    if (!companion_alive(now)) {
      return "Pythia Host's tray app is not running on the PC. Sign in to the PC and start it.";
    }
    const auto found = pc.find("steamvr");
    if (found == pc.end() || !found->is_boolean() || !found->get<bool>()) {
      return "SteamVR is not installed on the PC.";
    }
    const auto missing = pc.find("missing");
    if (missing != pc.end() && missing->is_array() && !missing->empty()) {
      return kit.empty() ? "VR has not been set up on the PC yet. See VR in Pythia Host's settings." :
                           "Some of the VR parts are missing on the PC. See VR in Pythia Host's settings.";
    }
    return {};
  }

  void store_t::ask_start(int app_id, const std::string &device, std::int64_t now, const std::string &address) {
    // What was asked before and not yet collected is overtaken by this.
    requests.clear();
    requests.push_back({{"action", "start"}, {"appid", app_id}, {"device", device}, {"address", address}});
    // A new session: whichever headset plays it says what it has.
    controllers_seen = 0;
    asked_app = app_id;
    asked_at = now;
  }

  void store_t::ask_stop() {
    if (requests.size() >= most_requests) {
      requests.erase(requests.begin());
    }
    requests.push_back({{"action", "stop"}});
    asked_at = 0;
  }

  nlohmann::json store_t::device_status(std::int64_t now) const {
    nlohmann::json tree;
    const bool alive = companion_alive(now);
    tree["companion"] = alive;
    tree["ready"] = cannot_start(now).empty();
    tree["stage"] = "idle";
    tree["appid"] = 0;
    tree["ip"] = "";
    tree["port"] = 0;
    tree["headset"] = false;
    tree["game"] = false;
    tree["pairing"] = false;
    tree["message"] = "";
    if (alive) {
      // Only the names a headset is meant to see, each of the kind it expects.
      for (const char *name : {"stage", "ip", "message"}) {
        if (const auto found = state.find(name); found != state.end() && found->is_string()) {
          tree[name] = *found;
        }
      }
      for (const char *name : {"appid", "port"}) {
        if (const auto found = state.find(name); found != state.end() && found->is_number_integer()) {
          tree[name] = *found;
        }
      }
      for (const char *name : {"headset", "game", "pairing"}) {
        if (const auto found = state.find(name); found != state.end() && found->is_boolean()) {
          tree[name] = *found;
        }
      }
      // Numbers about the stream, by name: frame rate, load, delay. Only numbers, and not many.
      if (const auto found = state.find("stats"); found != state.end() && found->is_object()) {
        auto &stats = tree["stats"] = nlohmann::json::object();
        for (const auto &[name, number] : found->items()) {
          if (number.is_number() && name.size() <= 24 && stats.size() < 16) {
            stats[name] = number;
          }
        }
      }
      // A start was asked for a moment ago and the companion app has not said anything about it
      // yet: what it last reported (nothing running, or how the session before ended) is not
      // the answer to this one.
      const auto stage = tree["stage"].get<std::string>();
      if (asked_at != 0 && now - asked_at <= asked_seconds && (stage == "idle" || stage == "failed" || stage == "ending")) {
        tree["stage"] = "preparing";
        tree["appid"] = asked_app;
        tree["message"] = "";
      }
    }
    return tree;
  }

  bool store_t::change_hands(const std::map<std::string, std::string> &values, std::int64_t now) {
    const auto before = saved();
    const int app_id = session_app(now);
    const auto key = app_id > 0 ? std::to_string(app_id) : std::string {default_hold};

    for (const auto &[name, value] : values) {
      if (name == "glove") {
        if (is_glove(value)) {
          glove = value;
        }
        continue;
      }
      if (name == "grip") {
        if (is_grip(value)) {
          grip = value;
        }
        continue;
      }
      if (name == "input") {
        if (is_input(value)) {
          input = value;
        }
        continue;
      }
      if (name == "controller_like") {
        if (is_controller_like(value)) {
          controller_like = value;
        }
        continue;
      }
      if (name == "controllers") {
        // Said by the headset as its controllers are switched on and off. Not something to save.
        if (const auto count = number_from(value); count && *count >= 0) {
          controllers_seen = static_cast<int>(std::min<double>(*count, most_controllers));
        }
        continue;
      }
      if (name == "pause") {
        // A time, not a switch: a headset that goes away in the middle cannot leave the hands
        // without their trigger.
        pause_until = value == "1" ? now + pause_seconds : 0;
        continue;
      }
      const bool left = name.starts_with("left.");
      const std::string_view plain = left ? std::string_view {name}.substr(5) : std::string_view {name};
      hold_t probe;
      if (!field(probe, plain)) {
        continue;
      }
      const auto read = number_from(value);
      if (!read) {
        continue;
      }
      // The game gets a hold of its own the first time one is set while it runs, starting from
      // the one it was using.
      if (!holds.contains(key)) {
        holds[key] = hold_for(app_id);
      }
      auto &hands = holds[key];
      if (left && !hands.left) {
        hands.left = hands.right;
      }
      *field(left ? *hands.left : hands.right, plain) = within_limits(plain, *read);
    }
    return saved() != before;
  }

  std::string store_t::hands_text(std::int64_t now) const {
    const int app_id = session_app(now);
    const auto hands = hold_for(app_id);
    std::ostringstream text;
    text << "like=touch\n"
         << "glove=" << glove << '\n'
         << "grip=" << grip << '\n'
         << "input=" << input << '\n'
         << "controllers=" << controllers_seen << '\n'
         << "using=" << (controllers_in_use() ? "controllers" : "hands") << '\n'
         << "controller_like=" << controller_like << '\n';
    for (const auto &names : {turns, shifts}) {
      for (auto name : names) {
        text << name << '=' << number(value_of(hands.right, name)) << '\n';
      }
    }
    for (const auto &names : {turns, shifts}) {
      for (auto name : names) {
        text << "left." << name << '=' << number(value_of(hands.left ? *hands.left : hands.right, name)) << '\n';
      }
    }
    text << "pause=" << (pause_until > now ? 1 : 0) << '\n'
         << "game=" << app_id << '\n'
         << "own=" << (app_id > 0 && holds.contains(std::to_string(app_id)) ? 1 : 0) << '\n';
    return text.str();
  }

  std::string store_t::hands_file(std::int64_t now) const {
    const auto hands = hold_for(session_app(now));
    std::ostringstream text;
    for (const auto &names : {turns, shifts}) {
      for (auto name : names) {
        text << name << '=' << number(value_of(hands.right, name)) << '\n';
      }
    }
    // Without lines of its own the driver gives the left hand the mirror of the right.
    if (hands.left) {
      for (const auto &names : {turns, shifts}) {
        for (auto name : names) {
          text << "left." << name << '=' << number(value_of(*hands.left, name)) << '\n';
        }
      }
    }
    text << "glove=" << glove << '\n'
         << "grip=" << grip << '\n'
         << "pause_until=" << pause_until << '\n'
         // For the parts of the driver that are not a hand: which of the two games get, and what
         // they are told the controllers are (that one is read when SteamVR starts).
         << "input_now=" << (controllers_in_use() ? "controllers" : "hands") << '\n'
         << "controller_like=" << controller_like << '\n';
    return text.str();
  }

  std::string store_t::set_settings(const nlohmann::json &body) {
    if (!body.is_object()) {
      return "Expected an object";
    }
    if (body.contains("glove") && !is_glove(text_of(body, "glove"))) {
      return "glove is one of grip, fingers, hidden";
    }
    if (body.contains("grip") && !is_grip(text_of(body, "grip"))) {
      return "grip is one of middle, fist, none";
    }
    if (body.contains("input") && !is_input(text_of(body, "input"))) {
      return "input is one of auto, hands, controllers";
    }
    if (body.contains("controller_like") && !is_controller_like(text_of(body, "controller_like"))) {
      return "controller_like is one of sense, touch";
    }
    for (const char *name : {"kit", "address"}) {
      if (body.contains(name) && !body[name].is_string()) {
        return std::string {name} + " is text";
      }
    }
    if (body.contains("openxr_switch") && !body["openxr_switch"].is_boolean()) {
      return "openxr_switch is true or false";
    }
    if (body.contains("openxr_switch")) {
      openxr_switch = body["openxr_switch"].get<bool>();
    }
    if (body.contains("kit")) {
      kit = text_of(body, "kit");
      // Kept as a person would write it, without the slash at the end some add.
      while (kit.size() > 3 && (kit.back() == '\\' || kit.back() == '/')) {
        kit.pop_back();
      }
    }
    if (body.contains("address")) {
      address = text_of(body, "address");
    }
    if (body.contains("glove")) {
      glove = text_of(body, "glove");
    }
    if (body.contains("grip")) {
      grip = text_of(body, "grip");
    }
    if (body.contains("input")) {
      input = text_of(body, "input");
    }
    if (body.contains("controller_like")) {
      controller_like = text_of(body, "controller_like");
    }
    return {};
  }

  std::string store_t::set_hold(const nlohmann::json &body) {
    if (!body.is_object()) {
      return "Expected an object";
    }
    const auto key = text_of(body, "key");
    if (!is_hold_key(key)) {
      return "key is \"default\" or a Steam app id";
    }
    if (body.contains("remove") && body["remove"].is_boolean() && body["remove"].get<bool>()) {
      holds.erase(key);
      return {};
    }
    if (!body.contains("right") || !body["right"].is_object()) {
      return "Expected the right hand's numbers";
    }
    holds[key] = hands_from(body);
    return {};
  }

  nlohmann::json store_t::overview(std::int64_t now) const {
    nlohmann::json tree;
    tree["status"] = true;
    tree["companion"] = companion_alive(now);
    tree["cannot_start"] = cannot_start(now);
    tree["state"] = device_status(now);
    tree["pc"] = companion_alive(now) ? pc : nlohmann::json::object();
    tree["settings"] = {{"kit", kit}, {"address", address}, {"glove", glove}, {"grip", grip}, {"input", input}, {"controller_like", controller_like}, {"openxr_switch", openxr_switch}};
    // What the headset playing now has said it has, and which of the two games are getting.
    tree["controllers"] = {{"seen", controllers_seen}, {"in_use", controllers_in_use()}};
    auto &list = tree["holds"] = nlohmann::json::array();
    // The default always shows, set or not: it is what every game without its own uses.
    auto first = hands_json(holds.contains(std::string {default_hold}) ? holds.at(std::string {default_hold}) : hands_t {});
    first["key"] = default_hold;
    list.push_back(std::move(first));
    for (const auto &[key, hands] : holds) {
      if (key == default_hold) {
        continue;
      }
      auto entry = hands_json(hands);
      entry["key"] = key;
      list.push_back(std::move(entry));
    }
    tree["active"] = hold_key(session_app(now));
    tree["paused"] = pause_until > now;
    return tree;
  }

  // ---- the host's own store, with its files ------------------------------------------------------

  namespace {
    std::mutex store_mutex;
    store_t store;
    std::filesystem::path settings_path;
    std::filesystem::path hands_path;
    std::string hands_written;

    std::int64_t now_seconds() {
      return static_cast<std::int64_t>(std::time(nullptr));
    }

    /// Whole or not at all: written beside the file and moved over it. The driver reads this while a game runs.
    void write_whole(const std::filesystem::path &file, const std::string &text) {
      if (file.empty()) {
        return;
      }
      std::error_code ec;
      std::filesystem::create_directories(file.parent_path(), ec);
      auto beside = file;
      beside += ".new";
      {
        std::ofstream out(beside, std::ios::binary | std::ios::trunc);
        if (!out) {
          return;
        }
        out << text;
      }
      std::filesystem::rename(beside, file, ec);
      if (ec) {
        // Someone has the file open in a way that stops the move: write it where it is.
        std::ofstream out(file, std::ios::binary | std::ios::trunc);
        out << text;
        std::filesystem::remove(beside, ec);
      }
    }

#ifdef _WIN32
    constexpr const wchar_t *openxr_key = L"SOFTWARE\\Khronos\\OpenXR\\1";

    std::wstring wide(const std::string &text) {
      if (text.empty()) {
      return {};
      }
      const int size = MultiByteToWideChar(CP_UTF8, 0, text.data(), (int) text.size(), nullptr, 0);
      std::wstring out(size, L'\0');
      MultiByteToWideChar(CP_UTF8, 0, text.data(), (int) text.size(), out.data(), size);
      return out;
    }

    std::string narrow(const std::wstring &text) {
      if (text.empty()) {
      return {};
      }
      const int size = WideCharToMultiByte(CP_UTF8, 0, text.data(), (int) text.size(), nullptr, 0, nullptr, nullptr);
      std::string out(size, '\0');
      WideCharToMultiByte(CP_UTF8, 0, text.data(), (int) text.size(), out.data(), size, nullptr, nullptr);
      return out;
    }

    std::string read_registry(HKEY root, const wchar_t *key, const wchar_t *name, REGSAM view = 0) {
      HKEY opened = nullptr;
      if (RegOpenKeyExW(root, key, 0, KEY_QUERY_VALUE | view, &opened) != ERROR_SUCCESS) {
      return {};
      }
      wchar_t value[1024] = {};
      DWORD size = sizeof(value) - sizeof(wchar_t);
      DWORD type = 0;
      const auto result = RegQueryValueExW(opened, name, nullptr, &type, (BYTE *) value, &size);
      RegCloseKey(opened);
      if (result != ERROR_SUCCESS || (type != REG_SZ && type != REG_EXPAND_SZ)) {
      return {};
      }
      return narrow(value);
    }
#endif

    /// A path written as UTF-8 text, as everything that comes in as JSON is.
    std::filesystem::path as_path(const std::string &text) {
#ifdef _WIN32
      return std::filesystem::path {wide(text)};
#else
      return std::filesystem::path {text};
#endif
    }

    std::string as_text(const std::filesystem::path &path) {
#ifdef _WIN32
      return narrow(path.wstring());
#else
      return path.string();
#endif
    }

    /// The OpenXR runtime file every OpenXR program on this PC is sent to. Empty: none, or not Windows.
    std::string openxr_current() {
#ifdef _WIN32
      return read_registry(HKEY_LOCAL_MACHINE, openxr_key, L"ActiveRuntime");
#else
      return {};
#endif
    }

    bool openxr_write(const std::string &file) {
#ifdef _WIN32
      HKEY key = nullptr;
      if (RegCreateKeyExW(HKEY_LOCAL_MACHINE, openxr_key, 0, nullptr, 0, KEY_SET_VALUE, nullptr, &key, nullptr) != ERROR_SUCCESS) {
        return false;
      }
      const auto value = wide(file);
      const auto result = RegSetValueExW(key, L"ActiveRuntime", 0, REG_SZ, (const BYTE *) value.c_str(), (DWORD) ((value.size() + 1) * sizeof(wchar_t)));
      RegCloseKey(key);
      return result == ERROR_SUCCESS;
#else
      return false;
#endif
    }

    /// The name a runtime file gives itself ("SteamVR"), or the file's folder when it gives none.
    std::string openxr_name(const std::string &file) {
      if (file.empty()) {
      return {};
      }
      try {
        std::ifstream in(as_path(file));
        const auto tree = nlohmann::json::parse(in);
        const auto name = tree.at("runtime").value("name", std::string {});
        if (!name.empty()) {
          return name;
        }
      } catch (std::exception &) {
      }
      return as_text(as_path(file).parent_path().filename());
    }

    /**
     * The file is SteamVR's own OpenXR runtime, in a Steam library of the Steam this PC has
     * installed. The path comes from the companion app, which any program of the signed-in user
     * can pretend to be, and what is done with it sends every OpenXR program on the PC there:
     * so it is not taken on trust. Where Steam is comes from the machine's own registry, and
     * the file has to be the one Steam puts in its SteamVR folder.
     */
    bool is_steamvr_openxr(const std::string &file) {
#ifdef _WIN32
      std::error_code ec;
      const auto path = as_path(file);
      if (path.filename() != "steamxr_win64.json" || !std::filesystem::is_regular_file(path, ec)) {
        return false;
      }
      const auto steam = read_registry(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Valve\\Steam", L"InstallPath", KEY_WOW64_32KEY);
      if (steam.empty()) {
        return false;
      }
      // Steam's own folder, and every other library it lists.
      std::vector<std::filesystem::path> libraries {as_path(steam)};
      {
        std::ifstream list(as_path(steam) / "steamapps" / "libraryfolders.vdf");
        std::string line;
        while (std::getline(list, line)) {
          const auto name = line.find("\"path\"");
          if (name == std::string::npos) {
            continue;
          }
          const auto open = line.find('"', name + 6);
          const auto close = open == std::string::npos ? open : line.find('"', open + 1);
          if (close == std::string::npos) {
            continue;
          }
          std::string folder;
          for (std::size_t i = open + 1; i < close; i++) {
            if (line[i] == '\\' && i + 1 < close && line[i + 1] == '\\') {
              i++;
            }
            folder += line[i];
          }
          libraries.push_back(as_path(folder));
        }
      }
      for (const auto &library : libraries) {
        const auto expected = library / "steamapps" / "common" / "SteamVR" / "steamxr_win64.json";
        if (std::filesystem::equivalent(expected, path, ec) && std::filesystem::is_regular_file(expected.parent_path() / "bin" / "vrclient_x64.dll", ec)) {
          return true;
        }
      }
#endif
      return false;
    }

    std::string openxr_checked;  ///< The last file found to be SteamVR's: checking reads files, and this is asked every second.

    /// Call with the lock held, after the companion app has reported: switch, or put back.
    void follow_openxr(std::int64_t now) {
      const bool had_before = !store.openxr_before.empty();
      if (!store.openxr_switch && !had_before) {
        return;
      }
      auto steamvr = store.steamvr_openxr();
      if (!steamvr.empty() && steamvr != openxr_checked) {
        openxr_checked = is_steamvr_openxr(steamvr) ? steamvr : std::string {};
      }
      if (steamvr != openxr_checked) {
        steamvr.clear();
      }
      const auto wanted = store.openxr_wanted(openxr_current(), steamvr, now);
      if (!wanted.empty()) {
        openxr_write(wanted);
      }
      if (!wanted.empty() || had_before != !store.openxr_before.empty()) {
        write_whole(settings_path, store.saved().dump(2));
      }
    }

    /// Call with the lock held, after anything that could change what the driver reads.
    void write_hands() {
      const auto text = store.hands_file(now_seconds());
      if (text == hands_written) {
        return;
      }
      write_whole(hands_path, text);
      hands_written = text;
    }

    void save() {
      write_whole(settings_path, store.saved().dump(2));
    }
  }  // namespace

  void init(const std::filesystem::path &settings_file, const std::filesystem::path &hands_file) {
    std::lock_guard lg {store_mutex};
    settings_path = settings_file;
    hands_path = hands_file;
    store = {};
    hands_written.clear();
    try {
      std::ifstream in(settings_file);
      if (in) {
        store.load(nlohmann::json::parse(in));
      }
    } catch (std::exception &) {
      // A file that cannot be read is as good as none: the owner sets things again in the web UI.
    }
    write_hands();
    // A companion app that dies in the middle of a session cannot say the session is over. Look
    // every few seconds, for as long as the host runs, whether that has happened.
    static std::once_flag watching;
    std::call_once(watching, [] {
      std::thread([] {
        for (;;) {
          std::this_thread::sleep_for(std::chrono::seconds(5));
          std::lock_guard lock {store_mutex};
          if (store.openxr_before.empty()) {
            continue;
          }
          const auto back = store.openxr_abandoned(openxr_current(), now_seconds());
          if (!back.empty()) {
            openxr_write(back);
          }
          if (store.openxr_before.empty()) {
            save();
          }
        }
      }).detach();
    });
    // The host stopped while a session had the PC's OpenXR runtime at SteamVR. Nobody may come
    // to say that session is over, so it goes back now; a session that is in fact still running
    // has it changed again at the companion app's next report, a second from now.
    if (!store.openxr_before.empty()) {
      if (openxr_current() == store.openxr_set) {
        openxr_write(store.openxr_before);
      }
      store.openxr_before.clear();
      store.openxr_set.clear();
      save();
    }
  }

  nlohmann::json sync(const nlohmann::json &body) {
    std::lock_guard lg {store_mutex};
    const auto now = now_seconds();
    auto answer = store.sync(body, now);
    // A session starting or ending changes which game's hold is in use, and which OpenXR runtime.
    write_hands();
    follow_openxr(now);
    // Whether OpenXR games will find SteamVR: the companion app waits for this before it starts one.
    const auto steamvr = store.steamvr_openxr();
    answer["settings"]["openxr_ready"] = !store.openxr_switch || (!steamvr.empty() && openxr_current() == steamvr);
    return answer;
  }

  nlohmann::json device_status() {
    std::lock_guard lg {store_mutex};
    return store.device_status(now_seconds());
  }

  std::string device_start(int app_id, const std::string &device, const std::string &address) {
    std::lock_guard lg {store_mutex};
    auto why = store.cannot_start(now_seconds());
    if (why.empty()) {
      store.ask_start(app_id, device, now_seconds(), address);
    }
    return why;
  }

  void device_stop() {
    std::lock_guard lg {store_mutex};
    store.ask_stop();
  }

  std::string device_hands(const std::map<std::string, std::string> &values, bool may_change) {
    std::lock_guard lg {store_mutex};
    const auto now = now_seconds();
    if (may_change && !values.empty()) {
      if (store.change_hands(values, now)) {
        save();
      }
      write_hands();
    }
    return store.hands_text(now);
  }

  nlohmann::json overview() {
    std::lock_guard lg {store_mutex};
    auto tree = store.overview(now_seconds());
    // What the PC's OpenXR runtime is now, by the name it gives itself, and whether it is being
    // held at SteamVR for a session.
    const auto current = openxr_current();
    tree["openxr"] = {{"now", current}, {"name", openxr_name(current)}, {"held", !store.openxr_before.empty()}, {"before", openxr_name(store.openxr_before)}};
    return tree;
  }

  std::string set_settings(const nlohmann::json &body) {
    std::lock_guard lg {store_mutex};
    auto wrong = store.set_settings(body);
    if (wrong.empty()) {
      save();
      write_hands();
    }
    return wrong;
  }

  std::string set_hold(const nlohmann::json &body) {
    std::lock_guard lg {store_mutex};
    auto wrong = store.set_hold(body);
    if (wrong.empty()) {
      save();
      write_hands();
    }
    return wrong;
  }

}  // namespace vr_session
