/**
 * @file src/process.h
 * @brief Declarations for the startup and shutdown of the apps started by a streaming Session.
 */
#pragma once

#ifndef __kernel_entry
  #define __kernel_entry
#endif

#ifndef BOOST_PROCESS_VERSION
  #define BOOST_PROCESS_VERSION 1
#endif

// standard includes
#include <optional>
#include <unordered_map>

// lib includes
#include <boost/process/v1/child.hpp>
#include <boost/process/v1/group.hpp>
#include <boost/process/v1/environment.hpp>
#include <boost/process/v1/search_path.hpp>
#include <boost/property_tree/ptree.hpp>
#include <nlohmann/json.hpp>

// local includes
#include "config.h"
#include "platform/common.h"
#include "rtsp.h"
#include "utility.h"
#include "uuid.h"

#ifdef _WIN32
  #include "platform/windows/virtual_display.h"
#endif

#define VIRTUAL_DISPLAY_UUID "8902CB19-674A-403D-A587-41B092E900BA"
#define FALLBACK_DESKTOP_UUID "EAAC6159-089A-46A9-9E24-6436885F6610"
#define REMOTE_INPUT_UUID "8CB5C136-DA67-4F99-B4A1-F9CD35005CF4"
#define TERMINATE_APP_UUID "E16CBE1B-295D-4632-9A76-EC4180C857D3"

namespace proc {
  using file_t = util::safe_ptr_v2<FILE, int, fclose>;

#ifdef _WIN32
  extern VDISPLAY::DRIVER_STATUS vDisplayDriverStatus;
#endif

  typedef config::prep_cmd_t cmd_t;

  /**
   * pre_cmds -- guaranteed to be executed unless any of the commands fail.
   * detached -- commands detached from Sunshine
   * cmd -- Runs indefinitely until:
   *    No session is running and a different set of commands it to be executed
   *    Command exits
   * working_dir -- the process working directory. This is required for some games to run properly.
   * cmd_output --
   *    empty    -- The output of the commands are appended to the output of sunshine
   *    "null"   -- The output of the commands are discarded
   *    filename -- The output of the commands are appended to filename
   */
  struct ctx_t {
    std::vector<cmd_t> prep_cmds;
    std::vector<cmd_t> state_cmds;

    /**
     * Some applications, such as Steam, either exit quickly, or keep running indefinitely.
     *
     * Apps that launch normal child processes and terminate will be handled by the process
     * grouping logic (wait_all). However, apps that launch child processes indirectly or
     * into another process group (such as UWP apps) can only be handled by the auto-detach
     * heuristic which catches processes that exit 0 very quickly, but we won't have proper
     * process tracking for those.
     *
     * For cases where users just want to kick off a background process and never manage the
     * lifetime of that process, they can use detached commands for that.
     */
    std::vector<std::string> detached;

    std::string idx;
    std::string uuid;
    std::string name;
    std::string source;  ///< Fork: who made the entry, like "steam:3314790" from the tray app. Empty for entries made by hand.
    std::string cmd;
    std::string working_dir;
    std::string output;
    std::string image_path;
    std::string id;
    std::string gamepad;
    bool elevated;
    bool auto_detach;
    bool wait_all;
    bool virtual_display;
    bool virtual_display_primary;
    bool use_app_identity;
    bool per_client_app_identity;
    bool allow_client_commands;
    bool terminate_on_pause;
    int  scale_factor;
    std::chrono::seconds exit_timeout;
  };

  class proc_t {
  public:
    KITTY_DEFAULT_CONSTR_MOVE_THROW(proc_t)

    std::string display_name;
    std::string initial_display;
    std::string mode_changed_display;
    bool initial_hdr = false;
    bool virtual_display = false;
    bool allow_client_commands = false;

    proc_t(
      boost::process::v1::environment &&env,
      std::vector<ctx_t> &&apps
    ):
        _env(std::move(env)),
        _apps(std::move(apps)) {
    }

    void launch_input_only();

    int execute(const ctx_t& _app, std::shared_ptr<rtsp_stream::launch_session_t> launch_session);

    /**
     * @return `_app_id` if a process is running, otherwise returns `0`
     */
    int running();

    ~proc_t();

    const std::vector<ctx_t> &get_apps() const;
    std::vector<ctx_t> &get_apps();
    std::string get_app_image(int app_id);
    std::string get_last_run_app_name();
    std::string get_running_app_uuid();
    boost::process::v1::environment get_env();
    /**
     * @brief A client and its effective host policy (fork).
     */
    struct host_client_t {
      std::string uuid;
      std::string name;
      host_policy::settings_t policy;
    };

    /**
     * @param resuming_client The client resuming the session (fork). Becomes the session's host
     *        policy owner, and the display topology pause() reverted is re-applied with its policy.
     */
    void resume(const std::optional<host_client_t> &resuming_client = std::nullopt);
    void pause();
    void terminate(bool immediate = false, bool needs_refresh = true);

    /**
     * @brief Host policy state of the running app, for status APIs (fork).
     */
    struct host_status_t {
      std::string client_uuid;  ///< Client that launched (or last resumed) the app.
      std::string client_name;
      std::string app_name;
      std::string app_source;  ///< The running app's source marker, empty for entries made by hand.
      bool virtual_display;
      bool paused;  ///< No client connected; topology changes are reverted until resume.
      host_policy::settings_t policy;  ///< What the session wants (live toggles included).
      host_policy::display_e applied_display;  ///< What is applied to the topology right now.
      std::string display_name;  ///< GDI name of the streamed virtual display (like DISPLAY10), empty if none.
    };

    /**
     * @return Status of the running app, or nullopt when nothing runs.
     */
    std::optional<host_status_t> host_status();

    /**
     * @brief Change the running session's host policy immediately (fork).
     * @return False when nothing runs.
     */
    bool set_live_host_policy(const host_policy::settings_t &policy);

    /**
     * @brief Whether a client rejoining with this session asks for another size than the running
     * app's virtual display has (fork). False without a virtual display.
     */
    bool wants_other_display_size(const rtsp_stream::launch_session_t &session);

    /**
     * @brief Give the running app a virtual display of the size a rejoining client asks for (fork).
     *
     * The driver offers a virtual display only the size it was made with and the common 16:9
     * ones, so another shape (21:9, 32:9, 4:3) takes a new display: it is added, then the old
     * one is removed. Only to be called with no client streaming.
     *
     * @return True when the display was replaced.
     */
    bool reshape_virtual_display(const rtsp_stream::launch_session_t &session);

    /**
     * @brief Width and height of the running app's virtual display, zeros when it has none (fork).
     */
    std::pair<std::uint32_t, std::uint32_t> virtual_display_size();

    /**
     * @brief The size Windows has the running app's virtual display at right now, zeros when it
     * has none or it cannot be read (fork). It differs from virtual_display_size() when
     * something has changed the display's resolution since: a game going full screen at a
     * resolution of its own, most often.
     */
    std::pair<std::uint32_t, std::uint32_t> virtual_display_size_now();

  private:
    /**
     * @brief Apply the host policy's display topology to the current virtual display (fork).
     */
    void apply_host_display(host_policy::display_e display);

    /**
     * @brief Put the virtual display back at the size it was made for if Windows has it at
     * another (fork). Windows applies what it remembers of a display whenever the set of active
     * displays changes, so this follows every such change.
     *
     * A game can put the display at a resolution of its own, and that is left alone: with a
     * game on the display, call this only when virtual_display_at_its_size() was true before
     * the change.
     * @param after What has just happened, for the log.
     */
    void ensure_virtual_display_mode(const char *after);

    /**
     * @brief Whether Windows has the virtual display at the size it was made for (fork). True
     * also when there is none or it cannot be read: nothing to put right then.
     */
    bool virtual_display_at_its_size();

    // Fork: host policy display topology state for the running app.
    // Guarded by host_mutex in process.cpp: the config HTTP thread changes it live while the
    // stream thread pauses/resumes/terminates.
    host_policy::settings_t _live_policy;  ///< What the session wants.
    host_policy::display_e _host_display = host_policy::display_e::stock;  ///< Currently applied (stock = none).
    bool _host_display_paused = false;  ///< Reverted by pause(), to be re-applied by resume().

    // Fork: what the running app's virtual display was made with (see reshape_virtual_display).
    // Written by execute() and reshape_virtual_display(), both with no client streaming. Plain
    // numbers, not atomics: proc_t has to stay movable, and a reader a moment behind does no harm.
    std::uint32_t _vdisplay_width = 0;
    std::uint32_t _vdisplay_height = 0;
    int _vdisplay_fps = 0;  ///< In thousandths, as the driver takes it.
    uuid_util::uuid_t _vdisplay_uuid {};  ///< The client's or app's id, before the size is folded in.
    std::string _vdisplay_device_name;
    std::string _host_client_uuid;
    std::string _host_client_name;

    int _app_id = 0;
    std::string _app_name;

    boost::process::v1::environment _env;

    std::shared_ptr<rtsp_stream::launch_session_t> _launch_session;
    std::shared_ptr<config::input_t> _saved_input_config;

    std::vector<ctx_t> _apps;
    ctx_t _app;
    std::chrono::steady_clock::time_point _app_launch_time;

    // If no command associated with _app_id, yet it's still running
    bool placebo {};

    boost::process::v1::child _process;
    boost::process::v1::group _process_group;

    file_t _pipe;
    std::vector<cmd_t>::const_iterator _app_prep_it;
    std::vector<cmd_t>::const_iterator _app_prep_begin;
  };

  boost::filesystem::path
  find_working_directory(const std::string &cmd, const boost::process::v1::environment &env);

  /**
   * @brief Calculate a stable id based on name and image data
   * @return Tuple of id calculated without index (for use if no collision) and one with.
   */
  std::tuple<std::string, std::string> calculate_app_id(const std::string &app_name, std::string app_image_path, int index);

  std::string validate_app_image_path(std::string app_image_path);
  void refresh(const std::string &file_name, bool needs_terminate = true);
  void migrate_apps(nlohmann::json* fileTree_p, nlohmann::json* inputTree_p);
  std::optional<proc::proc_t> parse(const std::string &file_name);

  /**
   * @brief Initialize proc functions
   * @return Unique pointer to `deinit_t` to manage cleanup
   */
  std::unique_ptr<platf::deinit_t> init();

  /**
   * @brief Terminates all child processes in a process group.
   * @param proc The child process itself.
   * @param group The group of all children in the process tree.
   * @param exit_timeout The timeout to wait for the process group to gracefully exit.
   */
  void terminate_process_group(boost::process::v1::child &proc, boost::process::v1::group &group, std::chrono::seconds exit_timeout);

  extern proc_t proc;

  extern int input_only_app_id;
  extern std::string input_only_app_id_str;
  extern int terminate_app_id;
  extern std::string terminate_app_id_str;
}  // namespace proc

#ifdef BOOST_PROCESS_VERSION
  #undef BOOST_PROCESS_VERSION
#endif
