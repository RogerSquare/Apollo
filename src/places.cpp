/**
 * @file src/places.cpp
 * @brief The pictures this PC offers a paired device as places to sit in (fork). See places.h.
 */
// class header include
#include "places.h"

// standard includes
#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <system_error>
#include <vector>

// local includes
#include "branding.h"
#include "config.h"
#include "platform/common.h"

namespace fs = std::filesystem;

namespace places {
  namespace {
    /// What marks a place's small picture: `Crypt room.card.jpg` beside `Crypt room.jpg`.
    const std::string CARD_ENDING = ".card.jpg";

    /// A place's parts: the name a device asks by, and what the file's name ends in after the
    /// place's own name.
    struct part_name_t {
      const char *name;
      const char *ending;
    };
    constexpr part_name_t PARTS[] = {
      {"card", ".card.jpg"},
      {"depth", ".depth.png"},
      {"motion", ".motion.mp4"},
      {"motion-map", ".motion.json"},
    };

    std::string utf8(const fs::path &path) {
      const auto text = path.u8string();
      return {text.begin(), text.end()};
    }

    fs::path from_utf8(const std::string &text) {
      return fs::path {std::u8string {text.begin(), text.end()}};
    }

    /// Lower case for the letters a to z only, which is all a file's ending is compared by.
    std::string lower(std::string text) {
      std::transform(text.begin(), text.end(), text.begin(), [](unsigned char letter) {
        return letter >= 'A' && letter <= 'Z' ? static_cast<char>(letter - 'A' + 'a') : static_cast<char>(letter);
      });
      return text;
    }

    fs::path part_of(const fs::path &picture, const std::string &ending) {
      auto part = picture;
      part.replace_extension(ending);
      return part;
    }

    fs::path card_of(const fs::path &picture) {
      return part_of(picture, CARD_ENDING);
    }

    /// The parts a place has, each with its size and when it was written.
    nlohmann::json parts_of(const fs::path &picture) {
      auto found = nlohmann::json::object();
      for (const auto &part : PARTS) {
        std::error_code ec;
        const auto file = part_of(picture, part.ending);
        if (!fs::is_regular_file(file, ec) || ec) {
          continue;
        }
        const auto bytes = fs::file_size(file, ec);
        if (ec || bytes == 0 || bytes > MAX_BYTES) {
          continue;
        }
        const auto written = fs::last_write_time(file, ec);
        const auto modified = ec ? 0 : std::chrono::duration_cast<std::chrono::seconds>(std::chrono::file_clock::to_sys(written).time_since_epoch()).count();
        found[part.name] = {{"bytes", bytes}, {"modified", static_cast<std::int64_t>(modified)}};
      }
      return found;
    }

    struct place_t {
      fs::path picture;
      std::string id;
      std::string name;
      std::uintmax_t bytes;
      std::int64_t modified;
      bool card;
    };

    /// The folder's places, by name. Anything that cannot be read is left out, not reported.
    std::vector<place_t> read(const fs::path &dir) {
      std::vector<place_t> found;
      std::error_code ec;
      for (fs::directory_iterator it {dir, ec}, end; !ec && it != end; it.increment(ec)) {
        try {
          std::error_code each;
          if (!it->is_regular_file(each) || each) {
            continue;
          }
          const auto &picture = it->path();
          const auto id = utf8(picture.filename());
          if (id.empty() || id.front() == '.' || lower(id).ends_with(CARD_ENDING) || !is_picture(picture)) {
            continue;
          }
          const auto bytes = it->file_size(each);
          if (each || bytes == 0 || bytes > MAX_BYTES) {
            continue;
          }
          const auto written = it->last_write_time(each);
          const auto modified = each ? 0 : std::chrono::duration_cast<std::chrono::seconds>(std::chrono::file_clock::to_sys(written).time_since_epoch()).count();
          found.push_back({picture, id, utf8(picture.stem()), bytes, static_cast<std::int64_t>(modified), fs::is_regular_file(card_of(picture), each)});
        } catch (const std::exception &) {
          // A name that will not go into UTF-8: not offered.
        }
      }
      std::sort(found.begin(), found.end(), [](const place_t &a, const place_t &b) {
        const auto left = lower(a.name);
        const auto right = lower(b.name);
        return left != right ? left < right : a.id < b.id;
      });
      return found;
    }
  }  // namespace

  fs::path folder() {
    if (!config::sunshine.places_dir.empty()) {
      return from_utf8(config::sunshine.places_dir);
    }
#ifdef _WIN32
    const wchar_t *shared = _wgetenv(L"PUBLIC");
    return fs::path {shared ? shared : L"C:\\Users\\Public"} / L"Pictures" / (BRAND_VENDOR_W L" Places");
#else
    return platf::appdata() / "places";
#endif
  }

  void make_folder(const fs::path &dir) {
    std::error_code ec;
    fs::create_directories(dir, ec);
  }

  nlohmann::json list(const fs::path &dir) {
    auto entries = nlohmann::json::array();
    for (const auto &place : read(dir)) {
      entries.push_back({
        {"id", place.id},
        {"name", place.name},
        {"bytes", place.bytes},
        {"modified", place.modified},
        {"card", place.card},
        {"parts", parts_of(place.picture)},
      });
    }
    std::string where;
    try {
      where = utf8(dir);
    } catch (const std::exception &) {
    }
    return {{"folder", where}, {"places", entries}};
  }

  std::optional<fs::path> file(const fs::path &dir, const std::string &id, const std::string &part) {
    if (id.empty()) {
      return std::nullopt;
    }
    // The part is one of a few names, each with its own ending: nothing of the device's
    // wording goes into the file's name.
    const char *ending = nullptr;
    for (const auto &known : PARTS) {
      if (part == known.name) {
        ending = known.ending;
      }
    }
    if (part != "picture" && !ending) {
      return std::nullopt;
    }
    for (const auto &place : read(dir)) {
      if (place.id != id) {
        continue;
      }
      if (part == "picture") {
        return place.picture;
      }
      const auto file = part_of(place.picture, ending);
      std::error_code ec;
      if (!fs::is_regular_file(file, ec) || ec) {
        return std::nullopt;
      }
      const auto bytes = fs::file_size(file, ec);
      return ec || bytes == 0 || bytes > MAX_BYTES ? std::nullopt : std::optional {file};
    }
    return std::nullopt;
  }

  bool is_picture(const fs::path &file) {
    return content_type(file).starts_with("image/");
  }

  std::string content_type(const fs::path &file) {
    std::string ending;
    try {
      ending = lower(utf8(file.extension()));
    } catch (const std::exception &) {
      return {};
    }
    if (ending == ".jpg" || ending == ".jpeg") {
      return "image/jpeg";
    }
    if (ending == ".png") {
      return "image/png";
    }
    if (ending == ".heic" || ending == ".heif") {
      return "image/heic";
    }
    if (ending == ".mp4") {
      return "video/mp4";
    }
    if (ending == ".json") {
      return "application/json";
    }
    return {};
  }
}  // namespace places
