/**
 * @file tests/unit/test_owned_library.cpp
 * @brief Test what the host keeps of the library a companion app reports (src/nvhttp.cpp, fork).
 */
#include "../tests_common.h"

#include <src/nvhttp.h>

// One test on purpose: what is kept lives for the life of the program, so the order matters.
TEST(OwnedLibrary, DeskSoundIsWhatTheCompanionSaidLast) {
  // A library with no setup part: nothing has been said.
  ASSERT_TRUE(nvhttp::set_owned_library(R"({"games":[]})"));
  EXPECT_EQ(nvhttp::desk_sound(), std::nullopt);

  ASSERT_TRUE(nvhttp::set_owned_library(R"({"games":[],"setup":{"desk":{"sound":false}}})"));
  EXPECT_EQ(nvhttp::desk_sound(), std::optional<bool> {false});

  ASSERT_TRUE(nvhttp::set_owned_library(R"({"games":[{"appid":620,"name":"Portal 2"}],"setup":{"steam":{"installed":true},"desk":{"sound":true}}})"));
  EXPECT_EQ(nvhttp::desk_sound(), std::optional<bool> {true});

  // Text that is not a library is refused and changes nothing.
  EXPECT_FALSE(nvhttp::set_owned_library(R"({"setup":{"desk":{"sound":false}}})"));
  EXPECT_FALSE(nvhttp::set_owned_library("not json"));
  EXPECT_EQ(nvhttp::desk_sound(), std::optional<bool> {true});

  // Anything but yes or no is taken as not said.
  ASSERT_TRUE(nvhttp::set_owned_library(R"({"games":[],"setup":{"desk":{"sound":"no"}}})"));
  EXPECT_EQ(nvhttp::desk_sound(), std::nullopt);
  ASSERT_TRUE(nvhttp::set_owned_library(R"({"games":[],"setup":{"desk":7}})"));
  EXPECT_EQ(nvhttp::desk_sound(), std::nullopt);
}
