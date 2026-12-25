/**
 * @file tests/unit/test_vr_session.cpp
 * @brief Test src/vr_session.*.
 */
#include "../tests_common.h"

#include <src/vr_session.h>

using vr_session::hands_t;
using vr_session::hold_t;
using vr_session::store_t;

namespace {
  constexpr std::int64_t now = 1'800'000'000;

  /// A store whose companion app has just reported: the PC has everything, and this session.
  store_t reported(const char *stage = "idle", int app_id = 0) {
    store_t store;
    store.kit = "D:\\Pythia-VR";
    store.sync({{"state", {{"stage", stage}, {"appid", app_id}, {"ip", "10.0.0.250"}, {"port", 55000}, {"headset", true}}},
                {"pc", {{"missing", nlohmann::json::array()}, {"steamvr", true}}}},
               now);
    return store;
  }
}  // namespace

TEST(VrLimits, TurnsAndShiftsStayWithinReason) {
  EXPECT_EQ(vr_session::within_limits("pitch", 200), 89);
  EXPECT_EQ(vr_session::within_limits("pitch", -200), -89);
  EXPECT_EQ(vr_session::within_limits("yaw", 400), 180);
  EXPECT_EQ(vr_session::within_limits("roll", -13.5), -13.5);
  EXPECT_EQ(vr_session::within_limits("z", 9), 0.15);
  EXPECT_EQ(vr_session::within_limits("x", -0.008), -0.008);
  EXPECT_EQ(vr_session::within_limits("y", std::nan("")), 0);
}

TEST(VrSaved, RoundTripsAndForgivesAHandEditedFile) {
  store_t store;
  store.kit = "D:\\Pythia-VR";
  store.address = "10.0.0.250";
  store.glove = "hidden";
  store.grip = "fist";
  store.input = "controllers";
  store.controller_like = "touch";
  store.holds["default"] = hands_t {hold_t {1, 2, 3, 0.01, 0.02, 0.03}, std::nullopt};
  store.holds["418650"] = hands_t {hold_t {-2, 13.5, 0, 0, 0, -0.008}, hold_t {-2, 13.5, 0, 0, 0, -0.008}};

  store_t again;
  again.load(store.saved());
  EXPECT_EQ(again.saved(), store.saved());
  EXPECT_EQ(again.input, "controllers");
  EXPECT_EQ(again.controller_like, "touch");
  EXPECT_EQ(again.holds.at("418650"), store.holds.at("418650"));
  EXPECT_FALSE(again.holds.at("default").left.has_value());

  store_t odd;
  odd.load(nlohmann::json::parse(R"({"kit":7,"glove":"mittens","grip":"fist","input":"feet","controller_like":5,
    "holds":{"default":{"right":{"pitch":500,"yaw":"left","z":-1}},"not a game":{},"0123":{},"620":"nothing"}})"));
  EXPECT_EQ(odd.kit, "");
  EXPECT_EQ(odd.glove, "grip");
  EXPECT_EQ(odd.grip, "fist");
  // A settings file from before there was a choice, or with a word that is none of them: as it
  // always was until a headset says it has controllers.
  EXPECT_EQ(odd.input, "auto");
  EXPECT_EQ(odd.controller_like, "sense");
  EXPECT_FALSE(odd.controllers_in_use());
  EXPECT_EQ(odd.holds.size(), 2u);
  EXPECT_EQ(odd.holds.at("default").right, (hold_t {89, 0, 0, 0, 0, -0.15}));
  EXPECT_EQ(odd.holds.at("620"), hands_t {});

  odd.load("not an object");
  EXPECT_EQ(odd.holds.size(), 2u);
}

TEST(VrCompanion, CountsAsGoneWhenItStopsReporting) {
  store_t store;
  EXPECT_FALSE(store.companion_alive(now));
  EXPECT_FALSE(store.cannot_start(now).empty());

  store = reported("playing", 418650);
  EXPECT_TRUE(store.companion_alive(now + vr_session::companion_alive_seconds));
  EXPECT_FALSE(store.companion_alive(now + vr_session::companion_alive_seconds + 1));
  EXPECT_EQ(store.session_app(now), 418650);
  // A session nobody reports on any more is not one a hold can be set for.
  EXPECT_EQ(store.session_app(now + 60), 0);
  EXPECT_EQ(reported("idle", 418650).session_app(now), 0);
  EXPECT_EQ(reported("failed", 418650).session_app(now), 0);
}

TEST(VrStart, SaysWhyNot) {
  EXPECT_TRUE(reported().cannot_start(now).empty());

  auto no_steamvr = reported();
  no_steamvr.pc["steamvr"] = false;
  EXPECT_NE(no_steamvr.cannot_start(now).find("SteamVR"), std::string::npos);

  auto parts = reported();
  parts.pc["missing"] = {"driver"};
  EXPECT_NE(parts.cannot_start(now).find("missing"), std::string::npos);
  parts.kit.clear();
  EXPECT_NE(parts.cannot_start(now).find("not been set up"), std::string::npos);

  EXPECT_NE(reported().cannot_start(now + 60).find("tray app"), std::string::npos);
}

TEST(VrRequests, AreHandedOverOnce) {
  auto store = reported();
  store.ask_start(620, "A headset", now);
  store.ask_stop();
  store.ask_start(418650, "Vision Pro", now);
  store.ask_stop();

  const auto answer = store.sync({}, now);
  ASSERT_EQ(answer["requests"].size(), 2u);
  EXPECT_EQ(answer["requests"][0], (nlohmann::json {{"action", "start"}, {"appid", 418650}, {"device", "Vision Pro"}, {"address", ""}}));
  EXPECT_EQ(answer["requests"][1], (nlohmann::json {{"action", "stop"}}));
  EXPECT_EQ(answer["settings"]["kit"], "D:\\Pythia-VR");
  EXPECT_TRUE(store.sync({}, now)["requests"].empty());

  for (int i = 0; i < 40; i++) {
    store.ask_stop();
  }
  EXPECT_LE(store.sync({}, now)["requests"].size(), 8u);
}

TEST(VrStatus, TellsADeviceOnlyWhatItExpects) {
  auto store = reported("waiting", 418650);
  store.state["secret"] = "not for devices";
  store.state["port"] = "not a number";
  const auto told = store.device_status(now);
  EXPECT_EQ(told["stage"], "waiting");
  EXPECT_EQ(told["appid"], 418650);
  EXPECT_EQ(told["ip"], "10.0.0.250");
  EXPECT_EQ(told["port"], 0);
  EXPECT_EQ(told["headset"], true);
  EXPECT_EQ(told["ready"], true);
  EXPECT_FALSE(told.contains("secret"));

  const auto later = store.device_status(now + 60);
  EXPECT_EQ(later["companion"], false);
  EXPECT_EQ(later["stage"], "idle");
  EXPECT_EQ(later["ready"], false);
}

TEST(VrStatus, AStartJustAskedForIsNotAnsweredWithTheSessionBefore) {
  auto store = reported("failed", 620);
  store.state["message"] = "The game did not start in VR on the PC.";
  EXPECT_EQ(store.device_status(now)["stage"], "failed");

  store.ask_start(418650, "Vision Pro", now);
  auto told = store.device_status(now + 1);
  EXPECT_EQ(told["stage"], "preparing");
  EXPECT_EQ(told["appid"], 418650);
  EXPECT_EQ(told["message"], "");

  // The companion app's own word counts as soon as it has one.
  store.sync({{"state", {{"stage", "waiting"}, {"appid", 418650}, {"ip", "10.0.0.250"}, {"port", 55000}}}}, now + 2);
  EXPECT_EQ(store.device_status(now + 2)["stage"], "waiting");

  // And a companion app that never picks it up is not covered for long.
  auto silent = reported("failed", 620);
  silent.ask_start(418650, "Vision Pro", now);
  silent.sync({{"state", {{"stage", "failed"}, {"appid", 620}}}}, now + vr_session::asked_seconds + 1);
  EXPECT_EQ(silent.device_status(now + vr_session::asked_seconds + 1)["stage"], "failed");

  // Asking for the end takes the cover away at once.
  auto ended = reported();
  ended.ask_start(418650, "Vision Pro", now);
  ended.ask_stop();
  EXPECT_EQ(ended.device_status(now + 1)["stage"], "idle");
}

TEST(VrOpenXr, IsOnlyTouchedWhenTheOwnerSaidSo) {
  auto store = reported("playing", 620980);
  EXPECT_EQ(store.openxr_wanted("C:\\Other\\other.json", "D:\\SteamVR\\steamxr_win64.json", now), "");
  EXPECT_EQ(store.openxr_before, "");
}

TEST(VrOpenXr, IsSteamVrsForASessionAndPutBackAfter) {
  const std::string other = "C:\\Other\\other.json";
  const std::string steamvr = "D:\\SteamVR\\steamxr_win64.json";
  auto store = reported("preparing", 620980);
  store.openxr_switch = true;

  EXPECT_EQ(store.openxr_wanted(other, steamvr, now), steamvr);
  EXPECT_EQ(store.openxr_before, other);
  // Asked again every second: nothing more to do, and what goes back stays what it was at first.
  EXPECT_EQ(store.openxr_wanted(steamvr, steamvr, now), "");
  EXPECT_EQ(store.openxr_before, other);
  // It survives a restart of the host in the middle of a session.
  store_t again;
  again.load(store.saved());
  EXPECT_EQ(again.openxr_before, other);
  EXPECT_EQ(again.openxr_set, steamvr);

  store.sync({{"state", {{"stage", "idle"}, {"appid", 0}}}}, now);
  EXPECT_EQ(store.openxr_wanted(steamvr, steamvr, now), other);
  EXPECT_EQ(store.openxr_before, "");
  EXPECT_EQ(store.openxr_wanted(other, steamvr, now), "");
}

TEST(VrOpenXr, IsLeftAloneWhenItNeedsNoChangeOrCannotBeChanged) {
  const std::string steamvr = "D:\\SteamVR\\steamxr_win64.json";
  auto store = reported("playing", 620980);
  store.openxr_switch = true;
  // Already SteamVR's: nothing is changed, so nothing is put back later.
  EXPECT_EQ(store.openxr_wanted(steamvr, steamvr, now), "");
  EXPECT_EQ(store.openxr_before, "");
  // SteamVR's file not known, or not found to be SteamVR's.
  EXPECT_EQ(store.openxr_wanted("C:\\Other\\other.json", "", now), "");
  EXPECT_EQ(store.openxr_before, "");
}

TEST(VrOpenXr, IsNotPutBackOverSomeoneElsesChange) {
  const std::string steamvr = "D:\\SteamVR\\steamxr_win64.json";
  auto store = reported("playing", 620980);
  store.openxr_switch = true;
  EXPECT_EQ(store.openxr_wanted("C:\\Other\\other.json", steamvr, now), steamvr);

  store.sync({{"state", {{"stage", "idle"}}}}, now);
  // Something else set a third runtime meanwhile: that is not ours to undo, and it is not asked about again.
  EXPECT_EQ(store.openxr_wanted("C:\\Third\\third.json", steamvr, now), "");
  EXPECT_EQ(store.openxr_before, "");
}

TEST(VrOpenXr, WaitsForTheCompanionAppBeforePuttingBack) {
  const std::string steamvr = "D:\\SteamVR\\steamxr_win64.json";
  auto store = reported("playing", 620980);
  store.openxr_switch = true;
  EXPECT_EQ(store.openxr_wanted("C:\\Other\\other.json", steamvr, now), steamvr);
  // The companion app went quiet: the session may well be running still.
  EXPECT_EQ(store.openxr_wanted(steamvr, steamvr, now + 60), "");
  EXPECT_EQ(store.openxr_before, "C:\\Other\\other.json");
}

TEST(VrOpenXr, IsPutBackWithoutTheCompanionAppOnceItHasBeenSilentLongEnough) {
  const std::string other = "C:\\Other\\other.json";
  const std::string steamvr = "D:\\SteamVR\\steamxr_win64.json";
  auto store = reported("playing", 620980);
  store.openxr_switch = true;
  EXPECT_EQ(store.openxr_wanted(other, steamvr, now), steamvr);

  // A missed report or two is not a companion app that has gone.
  EXPECT_EQ(store.openxr_abandoned(steamvr, now + vr_session::companion_gone_seconds - 1), "");
  EXPECT_EQ(store.openxr_before, other);
  EXPECT_EQ(store.openxr_abandoned(steamvr, now + vr_session::companion_gone_seconds), other);
  EXPECT_EQ(store.openxr_before, "");
  // Once, and nothing is left to do when it comes back.
  EXPECT_EQ(store.openxr_abandoned(other, now + 60), "");
  store.sync({{"state", {{"stage", "idle"}}}}, now + 61);
  EXPECT_EQ(store.openxr_wanted(other, steamvr, now + 61), "");

  // Nothing was changed: nothing to put back, however long the silence.
  auto untouched = reported("playing", 620980);
  EXPECT_EQ(untouched.openxr_abandoned(other, now + 600), "");
}

TEST(VrStatus, PassesOnNumbersAndNothingElse) {
  auto store = reported("playing", 418650);
  store.state["stats"] = {{"fps", 90}, {"gpu", 46.5}, {"note", "not a number"}, {"nested", {{"a", 1}}}};
  const auto told = store.device_status(now);
  EXPECT_EQ(told["stats"], (nlohmann::json {{"fps", 90}, {"gpu", 46.5}}));
  EXPECT_FALSE(reported("playing", 418650).device_status(now).contains("stats"));
}

TEST(VrRequests, CarryWhereTheDeviceAskedFrom) {
  auto store = reported();
  store.ask_start(418650, "Vision Pro", now, "10.0.0.77");
  EXPECT_EQ(store.sync({}, now)["requests"][0]["address"], "10.0.0.77");
}

TEST(VrHands, AChangeDuringASessionBelongsToThatGame) {
  auto store = reported("playing", 418650);
  store.holds["default"] = hands_t {hold_t {5, 0, 0, 0, 0, 0}, std::nullopt};

  EXPECT_TRUE(store.change_hands({{"yaw", "13.5"}, {"z", "-0.008"}}, now));
  // It starts from the hold the game was using, and the default stays as it was.
  EXPECT_EQ(store.holds.at("418650").right, (hold_t {5, 13.5, 0, 0, 0, -0.008}));
  EXPECT_EQ(store.holds.at("default").right, (hold_t {5, 0, 0, 0, 0, 0}));
  EXPECT_FALSE(store.holds.at("418650").left.has_value());

  // The left hand follows the right until it is given numbers of its own.
  EXPECT_TRUE(store.change_hands({{"left.roll", "4"}}, now));
  EXPECT_EQ(*store.holds.at("418650").left, (hold_t {5, 13.5, 4, 0, 0, -0.008}));

  EXPECT_FALSE(store.change_hands({{"yaw", "13.5"}}, now));
  EXPECT_FALSE(store.change_hands({{"yaw", "sideways"}, {"wobble", "3"}, {"glove", "mittens"}, {"left.", "1"}}, now));
  EXPECT_TRUE(store.change_hands({{"pitch", "200"}, {"glove", "fingers"}, {"grip", "none"}}, now));
  EXPECT_EQ(store.holds.at("418650").right.pitch, 89);
  EXPECT_EQ(store.glove, "fingers");
  EXPECT_EQ(store.grip, "none");
}

TEST(VrHands, WithNoSessionTheDefaultIsChanged) {
  auto store = reported();
  EXPECT_TRUE(store.change_hands({{"roll", "-7"}}, now));
  EXPECT_EQ(store.holds.at("default").right.roll, -7);
  EXPECT_EQ(store.holds.size(), 1u);
}

TEST(VrHands, APauseEndsByItself) {
  auto store = reported("playing", 418650);
  // A pause is not something to save.
  EXPECT_FALSE(store.change_hands({{"pause", "1"}}, now));
  EXPECT_EQ(store.pause_until, now + vr_session::pause_seconds);
  EXPECT_NE(store.hands_text(now).find("pause=1\n"), std::string::npos);
  EXPECT_NE(store.hands_text(now + vr_session::pause_seconds).find("pause=0\n"), std::string::npos);
  store.change_hands({{"pause", "0"}}, now);
  EXPECT_EQ(store.pause_until, 0);
}

TEST(VrHands, TheDriverFileHoldsWhatIsInUse) {
  auto store = reported("playing", 418650);
  store.holds["418650"] = hands_t {hold_t {-2, 13.5, 0, 0, 0, -0.008}, std::nullopt};
  store.holds["default"] = hands_t {hold_t {1, 1, 1, 0, 0, 0}, hold_t {2, 2, 2, 0, 0, 0}};

  EXPECT_EQ(store.hands_file(now),
            "pitch=-2.0000\nyaw=13.5000\nroll=0.0000\nx=0.0000\ny=0.0000\nz=-0.0080\n"
            "glove=grip\ngrip=middle\npause_until=0\ninput_now=hands\ncontroller_like=sense\n");
  // Once the session is over, or for a game without a hold of its own, the default is what counts.
  EXPECT_EQ(reported("playing", 620).hands_file(now), "pitch=0.0000\nyaw=0.0000\nroll=0.0000\nx=0.0000\ny=0.0000\nz=0.0000\nglove=grip\ngrip=middle\npause_until=0\ninput_now=hands\ncontroller_like=sense\n");
  store.sync({{"state", {{"stage", "idle"}, {"appid", 0}}}}, now);
  EXPECT_EQ(store.hands_file(now),
            "pitch=1.0000\nyaw=1.0000\nroll=1.0000\nx=0.0000\ny=0.0000\nz=0.0000\n"
            "left.pitch=2.0000\nleft.yaw=2.0000\nleft.roll=2.0000\nleft.x=0.0000\nleft.y=0.0000\nleft.z=0.0000\n"
            "glove=grip\ngrip=middle\npause_until=0\ninput_now=hands\ncontroller_like=sense\n");
}

TEST(VrHands, TheTextForAHeadsetReadsBackTheSame) {
  auto store = reported("playing", 418650);
  store.change_hands({{"pitch", "-2"}, {"yaw", "13.5"}, {"z", "-0.008"}}, now);
  const auto text = store.hands_text(now);
  EXPECT_NE(text.find("like=touch\nglove=grip\ngrip=middle\ninput=auto\ncontrollers=0\nusing=hands\ncontroller_like=sense\npitch=-2.0000\nyaw=13.5000\n"), std::string::npos);
  // The left hand's numbers are told even when they are the right's.
  EXPECT_NE(text.find("left.yaw=13.5000\n"), std::string::npos);
  EXPECT_NE(text.find("game=418650\nown=1\n"), std::string::npos);
  EXPECT_NE(reported().hands_text(now).find("game=0\nown=0\n"), std::string::npos);
}

TEST(VrControllers, OnAutomaticTheHeadsetDecides) {
  auto store = reported("playing", 418650);
  // Nothing said: hands, as it was before there were controllers.
  EXPECT_FALSE(store.controllers_in_use());
  EXPECT_NE(store.hands_file(now).find("input_now=hands\n"), std::string::npos);

  // How many it has is not something to save.
  EXPECT_FALSE(store.change_hands({{"controllers", "2"}}, now));
  EXPECT_EQ(store.controllers_seen, 2);
  EXPECT_TRUE(store.controllers_in_use());
  EXPECT_NE(store.hands_file(now).find("input_now=controllers\n"), std::string::npos);
  EXPECT_NE(store.hands_text(now).find("input=auto\ncontrollers=2\nusing=controllers\n"), std::string::npos);
  EXPECT_EQ(store.overview(now)["controllers"], (nlohmann::json {{"seen", 2}, {"in_use", true}}));

  // Switched off again in the middle of a game.
  store.change_hands({{"controllers", "0"}}, now);
  EXPECT_FALSE(store.controllers_in_use());
  EXPECT_NE(store.hands_file(now).find("input_now=hands\n"), std::string::npos);

  // What is not a count changes nothing; a silly count is cut down.
  store.change_hands({{"controllers", "2"}}, now);
  store.change_hands({{"controllers", "two"}}, now);
  store.change_hands({{"controllers", "-1"}}, now);
  EXPECT_EQ(store.controllers_seen, 2);
  store.change_hands({{"controllers", "900"}}, now);
  EXPECT_EQ(store.controllers_seen, vr_session::most_controllers);
}

TEST(VrControllers, AChoiceOverrulesWhatTheHeadsetHas) {
  auto store = reported("playing", 418650);
  store.change_hands({{"controllers", "2"}}, now);

  // Chosen in the headset: saved, like the other choices.
  EXPECT_TRUE(store.change_hands({{"input", "hands"}}, now));
  EXPECT_FALSE(store.controllers_in_use());
  EXPECT_NE(store.hands_text(now).find("input=hands\ncontrollers=2\nusing=hands\n"), std::string::npos);

  store.change_hands({{"controllers", "0"}}, now);
  EXPECT_TRUE(store.change_hands({{"input", "controllers"}}, now));
  EXPECT_TRUE(store.controllers_in_use());
  EXPECT_NE(store.hands_file(now).find("input_now=controllers\n"), std::string::npos);

  EXPECT_FALSE(store.change_hands({{"input", "feet"}}, now));
  EXPECT_EQ(store.input, "controllers");

  // What games are told the controllers are, from the headset's panel too: saved, and told back.
  EXPECT_NE(store.hands_text(now).find("using=controllers\ncontroller_like=sense\n"), std::string::npos);
  EXPECT_TRUE(store.change_hands({{"controller_like", "touch"}}, now));
  EXPECT_FALSE(store.change_hands({{"controller_like", "wand"}}, now));
  EXPECT_EQ(store.controller_like, "touch");
  EXPECT_NE(store.hands_text(now).find("controller_like=touch\n"), std::string::npos);
  EXPECT_NE(store.hands_file(now).find("controller_like=touch\n"), std::string::npos);
}

TEST(VrControllers, WhatAHeadsetHadIsForgottenWithItsSession) {
  auto store = reported("playing", 418650);
  store.change_hands({{"controllers", "2"}}, now);

  // The game goes on: it is kept, report after report.
  store.sync({{"state", {{"stage", "playing"}, {"appid", 418650}}}}, now + 1);
  EXPECT_EQ(store.controllers_seen, 2);

  // The session is over: the next one, maybe another headset's, starts from hands.
  store.sync({{"state", {{"stage", "idle"}, {"appid", 0}}}}, now + 2);
  EXPECT_EQ(store.controllers_seen, 0);
  EXPECT_NE(store.hands_file(now + 2).find("input_now=hands\n"), std::string::npos);

  // A headset that says what it has right after asking is not forgotten because the companion
  // app has not yet reported on the start.
  store.ask_start(620, "Vision Pro", now + 10);
  store.change_hands({{"controllers", "2"}}, now + 10);
  store.sync({{"state", {{"stage", "idle"}, {"appid", 0}}}}, now + 11);
  EXPECT_EQ(store.controllers_seen, 2);
  store.sync({{"state", {{"stage", "preparing"}, {"appid", 620}}}}, now + 12);
  store.sync({{"state", {{"stage", "playing"}, {"appid", 620}}}}, now + 30);
  EXPECT_EQ(store.controllers_seen, 2);

  // And asking for a game is a fresh start in itself.
  store.ask_start(418650, "Vision Pro", now + 40);
  EXPECT_EQ(store.controllers_seen, 0);
}

TEST(VrControllers, WhatGamesAreToldTheyAreGoesToTheDriver) {
  store_t store;
  EXPECT_NE(store.hands_file(now).find("controller_like=sense\n"), std::string::npos);
  EXPECT_FALSE(store.set_settings({{"controller_like", "wand"}}).empty());
  EXPECT_FALSE(store.set_settings({{"input", "feet"}}).empty());
  EXPECT_FALSE(store.set_settings({{"input", 2}}).empty());
  EXPECT_TRUE(store.set_settings({{"controller_like", "touch"}, {"input", "hands"}}).empty());
  EXPECT_NE(store.hands_file(now).find("input_now=hands\ncontroller_like=touch\n"), std::string::npos);
  EXPECT_EQ(store.overview(now)["settings"]["input"], "hands");
  EXPECT_EQ(store.overview(now)["settings"]["controller_like"], "touch");
}

TEST(VrWeb, SettingsAreCheckedBeforeAnyIsTaken) {
  store_t store;
  EXPECT_FALSE(store.set_settings({{"kit", "D:\\Pythia-VR\\"}, {"glove", "mittens"}}).empty());
  EXPECT_EQ(store.kit, "");
  EXPECT_FALSE(store.set_settings({{"address", 5}}).empty());
  EXPECT_FALSE(store.set_settings("kit").empty());

  EXPECT_TRUE(store.set_settings({{"kit", "D:\\Pythia-VR\\"}, {"address", "10.0.0.250"}, {"glove", "hidden"}, {"grip", "fist"}}).empty());
  EXPECT_EQ(store.kit, "D:\\Pythia-VR");
  EXPECT_EQ(store.address, "10.0.0.250");
  EXPECT_EQ(store.glove, "hidden");
  EXPECT_EQ(store.grip, "fist");
  // What is not named stays.
  EXPECT_TRUE(store.set_settings({{"address", ""}}).empty());
  EXPECT_EQ(store.kit, "D:\\Pythia-VR");
  EXPECT_EQ(store.address, "");
  EXPECT_TRUE(store.set_settings({{"kit", "D:\\"}}).empty());
  EXPECT_EQ(store.kit, "D:\\");
}

TEST(VrWeb, HoldsAreSetAndRemovedByGame) {
  store_t store;
  EXPECT_FALSE(store.set_hold({{"key", "Space Pirate Trainer"}, {"right", nlohmann::json::object()}}).empty());
  EXPECT_FALSE(store.set_hold({{"key", "418650"}}).empty());
  EXPECT_TRUE(store.set_hold({{"key", "418650"}, {"right", {{"pitch", -2}, {"yaw", 13.5}, {"z", -0.008}}}, {"left", nullptr}}).empty());
  EXPECT_EQ(store.holds.at("418650"), (hands_t {hold_t {-2, 13.5, 0, 0, 0, -0.008}, std::nullopt}));
  EXPECT_EQ(store.hold_key(418650), "418650");
  EXPECT_EQ(store.hold_key(620), "default");

  const auto shown = store.overview(now);
  ASSERT_EQ(shown["holds"].size(), 2u);
  EXPECT_EQ(shown["holds"][0]["key"], "default");
  EXPECT_EQ(shown["holds"][1]["key"], "418650");
  EXPECT_TRUE(shown["holds"][1]["left"].is_null());
  EXPECT_EQ(shown["active"], "default");

  EXPECT_TRUE(store.set_hold({{"key", "418650"}, {"remove", true}}).empty());
  EXPECT_EQ(store.hold_key(418650), "default");
}
