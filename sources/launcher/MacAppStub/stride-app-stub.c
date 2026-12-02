// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// The executable of the macOS bundles of Stride Launcher and Stride Game Studio, which the launcher writes in ~/Applications.
// A native executable makes the bundle the process that macOS asks the Documents permission for, in the bundle's name, and
// its children run under that permission. The bundle is signed on the machine: any change of its contents is a new identity,
// and macOS asks again. So this file holds nothing that changes with a version of the launcher or of .NET, and changes only
// with the bundle format: then raise MacAppBundle.Version in the launcher, and build it again with build.sh.
//
// Any program can start the bundle with arguments (open --args) and environment variables (open --env). So the program it
// runs comes from a fixed place, never from them: the global tool stride-launcher, with a fixed first argument for Game
// Studio. The launcher checks the rest.

#include <CoreFoundation/CoreFoundation.h>
#include <dirent.h>
#include <errno.h>
#include <limits.h>
#include <pwd.h>
#include <removefile.h>
#include <signal.h>
#include <spawn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

extern char **environ;

// Tells the launcher that it runs under its bundle, so that it doesn't hand off to the bundle again.
#define BUNDLE_VARIABLE "STRIDE_APP_BUNDLE"
#define LAUNCHER_ID "com.stride3d.launcher"
#define GAME_STUDIO_ID "com.stride3d.gamestudio"
// The launcher's mode that starts Game Studio, given its version and what to open.
#define GAME_STUDIO_ARGUMENT "/StartGameStudio"

static pid_t child;

static void forward_signal(int signal_number)
{
    if (child > 0)
        kill(child, signal_number);
}

static void alert(const char *title, const char *message)
{
    CFStringRef cf_title = CFStringCreateWithCString(NULL, title, kCFStringEncodingUTF8);
    CFStringRef cf_message = CFStringCreateWithCString(NULL, message, kCFStringEncodingUTF8);
    CFOptionFlags response;
    CFUserNotificationDisplayAlert(0, kCFUserNotificationCautionAlertLevel, NULL, NULL, NULL, cf_title, cf_message, NULL, NULL, NULL, &response);
    if (cf_title)
        CFRelease(cf_title);
    if (cf_message)
        CFRelease(cf_message);
}

static int copy_string(CFStringRef string, char *buffer, size_t size)
{
    return string && CFStringGetCString(string, buffer, (CFIndex)size, kCFStringEncodingUTF8);
}

static int is_directory(const char *path)
{
    struct stat info;
    return stat(path, &info) == 0 && S_ISDIR(info.st_mode);
}

// The folder of the .NET with the newest runtime, among the folders of the install script and of the installers. The
// launcher rolls forward to a newer major, so the newest runtime is the one that can run it when any can.
static int find_dotnet(const char *home, char *root, size_t size)
{
    char candidates[4][PATH_MAX];
    snprintf(candidates[0], PATH_MAX, "%s/.dotnet", home);
    snprintf(candidates[1], PATH_MAX, "/usr/local/share/dotnet");
    snprintf(candidates[2], PATH_MAX, "/opt/homebrew/opt/dotnet/libexec");
    snprintf(candidates[3], PATH_MAX, "/usr/local/opt/dotnet/libexec");
    long best = -1;
    for (int i = 0; i < 4; i++)
    {
        char muxer[PATH_MAX], runtimes[PATH_MAX];
        snprintf(muxer, PATH_MAX, "%s/dotnet", candidates[i]);
        snprintf(runtimes, PATH_MAX, "%s/shared/Microsoft.NETCore.App", candidates[i]);
        if (access(muxer, X_OK) != 0)
            continue;
        DIR *directory = opendir(runtimes);
        if (!directory)
            continue;
        struct dirent *entry;
        while ((entry = readdir(directory)) != NULL)
        {
            char *end;
            long major = strtol(entry->d_name, &end, 10);
            if (end != entry->d_name && *end == '.' && major > best)
            {
                best = major;
                snprintf(root, size, "%s", candidates[i]);
            }
        }
        closedir(directory);
    }
    return best >= 0;
}

// Variables that put code into the process that runs: dyld's, and those of the .NET host and runtime. This executable is
// signed with the hardened runtime, which ignores the first ones, but its child is not.
static int is_unsafe_variable(const char *variable)
{
    return strncmp(variable, "DYLD_", 5) == 0 || strncmp(variable, "DOTNET_", 7) == 0 || strncmp(variable, "COREHOST_", 9) == 0 || strncmp(variable, "CORECLR_", 8) == 0;
}

int main(int argc, char **argv)
{
    CFBundleRef bundle = CFBundleGetMainBundle();
    char identifier[256], name[256], bundle_path[PATH_MAX];
    if (!bundle || !copy_string(CFBundleGetIdentifier(bundle), identifier, sizeof identifier))
    {
        fprintf(stderr, "stride-app-stub: not in a bundle\n");
        return 1;
    }
    int game_studio = strcmp(identifier, GAME_STUDIO_ID) == 0;
    if (!game_studio && strcmp(identifier, LAUNCHER_ID) != 0)
    {
        fprintf(stderr, "stride-app-stub: unknown bundle %s\n", identifier);
        return 1;
    }
    if (!copy_string(CFBundleGetValueForInfoDictionaryKey(bundle, kCFBundleNameKey), name, sizeof name))
        snprintf(name, sizeof name, "%s", identifier);
    CFURLRef bundle_url = CFBundleCopyBundleURL(bundle);
    int has_bundle_path = bundle_url && CFURLGetFileSystemRepresentation(bundle_url, true, (UInt8 *)bundle_path, sizeof bundle_path);
    if (bundle_url)
        CFRelease(bundle_url);

    // From the user database, not from HOME, which comes from the environment.
    struct passwd *user = getpwuid(getuid());
    if (!user || !user->pw_dir)
    {
        fprintf(stderr, "stride-app-stub: no home folder\n");
        return 1;
    }
    char tool[PATH_MAX], store[PATH_MAX], message[2 * PATH_MAX], title[512];
    snprintf(tool, sizeof tool, "%s/.dotnet/tools/stride-launcher", user->pw_dir);
    snprintf(store, sizeof store, "%s/.dotnet/tools/.store/stride.launcher", user->pw_dir);
    if (access(tool, X_OK) != 0)
    {
        snprintf(title, sizeof title, "%s can't start", name);
        // dotnet tool uninstall runs no code of the tool that could remove the bundle. During an update, the command can be
        // missing for a moment, but the tool's folder in the store stays.
        if (!is_directory(store) && has_bundle_path && strlen(bundle_path) > 4 && strcmp(bundle_path + strlen(bundle_path) - 4, ".app") == 0)
        {
            removefile(bundle_path, NULL, REMOVEFILE_RECURSIVE);
            snprintf(message, sizeof message, "Stride Launcher is no longer installed (%s is gone), so this app was removed. To install it again, run: dotnet tool install -g Stride.Launcher", tool);
        }
        else
        {
            snprintf(message, sizeof message, "%s is missing. If Stride Launcher is being updated, try again in a moment. Otherwise, install it again: dotnet tool update -g Stride.Launcher", tool);
        }
        alert(title, message);
        return 1;
    }

    char **arguments = calloc((size_t)argc + 2, sizeof *arguments);
    if (!arguments)
        return 1;
    int count = 0;
    arguments[count++] = tool;
    if (game_studio)
        arguments[count++] = GAME_STUDIO_ARGUMENT;
    for (int i = 1; i < argc; i++)
        arguments[count++] = argv[i];
    arguments[count] = NULL;

    size_t variables = 0;
    while (environ[variables])
        variables++;
    char **environment = calloc(variables + 4, sizeof *environment);
    if (!environment)
        return 1;
    size_t kept = 0;
    for (size_t i = 0; i < variables; i++)
    {
        if (!is_unsafe_variable(environ[i]) && strncmp(environ[i], BUNDLE_VARIABLE "=", sizeof BUNDLE_VARIABLE) != 0)
            environment[kept++] = environ[i];
    }
    char bundle_variable[512], dotnet[PATH_MAX], dotnet_root[PATH_MAX + 32], dotnet_root_arm64[PATH_MAX + 32];
    snprintf(bundle_variable, sizeof bundle_variable, BUNDLE_VARIABLE "=%s", identifier);
    environment[kept++] = bundle_variable;
    // Without them, the tool's apphost only looks in /usr/local/share/dotnet (or /etc/dotnet/install_location).
    if (find_dotnet(user->pw_dir, dotnet, sizeof dotnet))
    {
        snprintf(dotnet_root, sizeof dotnet_root, "DOTNET_ROOT=%s", dotnet);
        snprintf(dotnet_root_arm64, sizeof dotnet_root_arm64, "DOTNET_ROOT_ARM64=%s", dotnet);
        environment[kept++] = dotnet_root;
        environment[kept++] = dotnet_root_arm64;
    }
    environment[kept] = NULL;

    // A child, not exec: the bundle stays the process that macOS holds responsible for the tool and what the tool starts.
    signal(SIGTERM, forward_signal);
    signal(SIGINT, forward_signal);
    signal(SIGHUP, forward_signal);
    int result = posix_spawn(&child, tool, NULL, NULL, arguments, environment);
    if (result != 0)
    {
        snprintf(title, sizeof title, "%s can't start", name);
        snprintf(message, sizeof message, "Could not start %s: %s", tool, strerror(result));
        alert(title, message);
        return 1;
    }
    int status;
    while (waitpid(child, &status, 0) < 0)
    {
        if (errno != EINTR)
            return 1;
    }
    return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}
