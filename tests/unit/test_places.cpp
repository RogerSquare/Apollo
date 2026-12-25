/**
 * @file tests/unit/test_places.cpp
 * @brief Test what a folder of pictures offers a paired device as places (src/places.cpp, fork).
 */
#include "../tests_common.h"

#include <filesystem>
#include <fstream>
#include <src/places.h>

namespace fs = std::filesystem;

namespace {
  /// A folder of its own for one test, gone afterwards.
  struct folder_t {
    fs::path dir;

    folder_t() {
      dir = fs::temp_directory_path() / ("pythia-places-test-" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
      fs::create_directories(dir);
    }

    ~folder_t() {
      std::error_code ec;
      fs::remove_all(dir, ec);
    }

    void put(const fs::path &name, const std::string &content = "picture") const {
      fs::create_directories((dir / name).parent_path());
      std::ofstream out {dir / name, std::ios::binary};
      out << content;
    }
  };

  std::vector<std::string> ids(const nlohmann::json &answer) {
    std::vector<std::string> found;
    for (const auto &place : answer["places"]) {
      found.push_back(place["id"].get<std::string>());
    }
    return found;
  }
}  // namespace

TEST(Places, AFolderOffersItsPicturesAndNothingElse) {
  folder_t folder;
  folder.put("Crypt room.jpg", "0123456789");
  folder.put("Crypt room.card.jpg");
  folder.put("beach.PNG");
  folder.put("Altus.heic");
  folder.put("notes.txt");
  folder.put("movie.mp4");
  folder.put(".hidden.jpg");
  folder.put("empty.jpg", "");
  folder.put("inner/deeper.jpg");

  const auto answer = places::list(folder.dir);
  // By name, whatever the case of its first letter; the card is not a place of its own.
  EXPECT_EQ(ids(answer), (std::vector<std::string> {"Altus.heic", "beach.PNG", "Crypt room.jpg"}));

  const auto &crypt = answer["places"][2];
  EXPECT_EQ(crypt["name"], "Crypt room");
  EXPECT_EQ(crypt["bytes"], 10);
  EXPECT_EQ(crypt["card"], true);
  EXPECT_GT(crypt["modified"].get<std::int64_t>(), 1'600'000'000);
  EXPECT_EQ(answer["places"][1]["card"], false);
  EXPECT_FALSE(answer["folder"].get<std::string>().empty());
}

TEST(Places, AFileIsOnlyEverOneTheListNamed) {
  folder_t folder;
  folder.put("Crypt room.jpg");
  folder.put("Crypt room.card.jpg");
  folder.put("beach.png");
  folder.put("notes.txt");
  folder.put("inner/deeper.jpg");
  // Beside the folder, where a name with ".." in it would point.
  const auto outside = folder.dir.parent_path() / (folder.dir.filename().string() + "-outside.jpg");
  {
    std::ofstream out {outside, std::ios::binary};
    out << "outside";
  }

  EXPECT_EQ(places::file(folder.dir, "Crypt room.jpg", "picture"), std::optional {folder.dir / "Crypt room.jpg"});
  EXPECT_EQ(places::file(folder.dir, "Crypt room.jpg", "card"), std::optional {folder.dir / "Crypt room.card.jpg"});
  // No card beside this one.
  EXPECT_EQ(places::file(folder.dir, "beach.png", "card"), std::nullopt);

  // Not places: another kind of file, the card by its own name, a folder further in.
  EXPECT_EQ(places::file(folder.dir, "notes.txt", "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "Crypt room.card.jpg", "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "inner/deeper.jpg", "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "inner\\deeper.jpg", "picture"), std::nullopt);

  // Not in the folder at all, however it is spelled.
  const auto name = outside.filename().string();
  EXPECT_EQ(places::file(folder.dir, "../" + name, "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "..\\" + name, "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, outside.string(), "picture"), std::nullopt);

  // A name is matched as the list wrote it, and a part is one of the two.
  EXPECT_EQ(places::file(folder.dir, "crypt room.jpg", "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "", "picture"), std::nullopt);
  EXPECT_EQ(places::file(folder.dir, "Crypt room.jpg", "anything"), std::nullopt);

  std::error_code ec;
  fs::remove(outside, ec);
}

TEST(Places, NoFolderOffersNothing) {
  const auto missing = fs::temp_directory_path() / "pythia-places-test-not-there";
  EXPECT_TRUE(places::list(missing)["places"].empty());
  EXPECT_EQ(places::file(missing, "Crypt room.jpg", "picture"), std::nullopt);
}

TEST(Places, OnlyPicturesHaveAType) {
  EXPECT_EQ(places::content_type("a.jpg"), "image/jpeg");
  EXPECT_EQ(places::content_type("a.JPEG"), "image/jpeg");
  EXPECT_EQ(places::content_type("a.png"), "image/png");
  EXPECT_EQ(places::content_type("a.heic"), "image/heic");
  EXPECT_EQ(places::content_type("a.exe"), "");
  EXPECT_EQ(places::content_type("jpg"), "");
}
