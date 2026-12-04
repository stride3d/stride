// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// The executable of the macOS bundles of Stride Launcher and Stride Game Studio in ~/Applications, which the launcher and Game
// Studio write. A native executable makes the bundle the process that macOS asks the Documents permission for, in the bundle's
// name, and its children run under that permission. The bundle is signed on the machine: any change of its contents is a new
// identity, and macOS asks again. So this file holds nothing that changes with a version of Stride or of .NET, and changes
// only with the bundle format: then raise the version of the bundles that need it (MacAppBundle), and build it again with
// build.sh.
//
// The launcher's bundle starts the global tool stride-launcher. Game Studio's bundle runs a request: its only argument names a
// property list in the per-user temporary folder, which holds the program, its arguments, its working folder and its
// environment (MacBundleStart.cs). Only the user's own processes can write there, and those can already change the tools that
// the bundles run. Keys that this file doesn't know are ignored, and missing ones take a default.

#include <CoreFoundation/CoreFoundation.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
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
#include <time.h>
#include <unistd.h>

extern char **environ;

// Tells the launcher that it runs under its bundle, so that it doesn't hand off to the bundle again.
#define BUNDLE_VARIABLE "STRIDE_APP_BUNDLE"
// Tells Game Studio the path of the bundle it runs under, so that it starts its next processes there too.
#define GAME_STUDIO_VARIABLE "STRIDE_GAMESTUDIO_BUNDLE"
#define LAUNCHER_ID "com.stride3d.launcher"
#define GAME_STUDIO_ID "com.stride3d.gamestudio"
#define REQUEST_FOLDER "stride/gamestudio-start"
#define REQUEST_MAX_AGE 60
#define REQUEST_MAX_SIZE (4 << 20)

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

// A copy of string to free, or NULL when it is not a string.
static char *new_string(CFTypeRef string)
{
    if (!string || CFGetTypeID(string) != CFStringGetTypeID())
        return NULL;
    CFIndex size = CFStringGetMaximumSizeForEncoding(CFStringGetLength(string), kCFStringEncodingUTF8) + 1;
    char *buffer = malloc((size_t)size);
    if (buffer && !CFStringGetCString(string, buffer, size, kCFStringEncodingUTF8))
    {
        free(buffer);
        return NULL;
    }
    return buffer;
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

// The variables that the bundles set themselves.
static int is_bundle_variable(const char *variable)
{
    return strncmp(variable, BUNDLE_VARIABLE "=", sizeof BUNDLE_VARIABLE) == 0 || strncmp(variable, GAME_STUDIO_VARIABLE "=", sizeof GAME_STUDIO_VARIABLE) == 0;
}

// The variables that launchd and LaunchServices set for the application they start, such as __CFBundleIdentifier: Game
// Studio gets those of this bundle, not those of the program that wrote the request, such as Terminal.
static int is_launch_variable(const char *variable)
{
    return strncmp(variable, "__CF", 4) == 0 || strncmp(variable, "XPC_", 4) == 0;
}

// Starts program as a child, not exec: the bundle stays the process that macOS holds responsible for it and what it starts.
// Returns its exit code once it exits; on failure, shows why in an alert.
static int run(const char *name, const char *program, char **arguments, char **environment, const char *folder)
{
    char title[512], message[2 * PATH_MAX];
    posix_spawn_file_actions_t actions;
    posix_spawn_file_actions_init(&actions);
    if (folder)
        posix_spawn_file_actions_addchdir_np(&actions, folder);
    signal(SIGTERM, forward_signal);
    signal(SIGINT, forward_signal);
    signal(SIGHUP, forward_signal);
    int result = posix_spawn(&child, program, &actions, NULL, arguments, environment);
    posix_spawn_file_actions_destroy(&actions);
    if (result != 0)
    {
        snprintf(title, sizeof title, "%s can't start", name);
        snprintf(message, sizeof message, "Could not start %s: %s", program, strerror(result));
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

static int run_launcher(const char *name, const char *bundle_path, int has_bundle_path, const char *home, int argc, char **argv)
{
    char tool[PATH_MAX], store[PATH_MAX], message[2 * PATH_MAX], title[512];
    snprintf(tool, sizeof tool, "%s/.dotnet/tools/stride-launcher", home);
    snprintf(store, sizeof store, "%s/.dotnet/tools/.store/stride.launcher", home);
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

    char **arguments = calloc((size_t)argc + 1, sizeof *arguments);
    if (!arguments)
        return 1;
    arguments[0] = tool;
    for (int i = 1; i < argc; i++)
        arguments[i] = argv[i];

    size_t variables = 0;
    while (environ[variables])
        variables++;
    char **environment = calloc(variables + 4, sizeof *environment);
    if (!environment)
        return 1;
    size_t kept = 0;
    for (size_t i = 0; i < variables; i++)
    {
        if (!is_unsafe_variable(environ[i]) && !is_bundle_variable(environ[i]))
            environment[kept++] = environ[i];
    }
    char bundle_variable[512], dotnet[PATH_MAX], dotnet_root[PATH_MAX + 32], dotnet_root_arm64[PATH_MAX + 32];
    snprintf(bundle_variable, sizeof bundle_variable, BUNDLE_VARIABLE "=%s", LAUNCHER_ID);
    environment[kept++] = bundle_variable;
    // Without them, the tool's apphost only looks in /usr/local/share/dotnet (or /etc/dotnet/install_location).
    if (find_dotnet(home, dotnet, sizeof dotnet))
    {
        snprintf(dotnet_root, sizeof dotnet_root, "DOTNET_ROOT=%s", dotnet);
        snprintf(dotnet_root_arm64, sizeof dotnet_root_arm64, "DOTNET_ROOT_ARM64=%s", dotnet);
        environment[kept++] = dotnet_root;
        environment[kept++] = dotnet_root_arm64;
    }
    environment[kept] = NULL;
    return run(name, tool, arguments, environment, NULL);
}

// The name of a request: 32 lowercase hexadecimal digits, as .NET writes a Guid with the format N.
static int is_request_name(const char *name)
{
    size_t length = strlen(name);
    if (length != 32)
        return 0;
    for (size_t i = 0; i < length; i++)
    {
        if (!((name[i] >= '0' && name[i] <= '9') || (name[i] >= 'a' && name[i] <= 'f')))
            return 0;
    }
    return 1;
}

// Reads and deletes the request of that name. Returns its dictionary, or NULL with the reason in error.
static CFDictionaryRef read_request(const char *name, char *error, size_t size)
{
    char folder[PATH_MAX], path[PATH_MAX];
    size_t length = confstr(_CS_DARWIN_USER_TEMP_DIR, folder, sizeof folder);
    if (length == 0 || length > sizeof folder)
    {
        snprintf(error, size, "There is no temporary folder.");
        return NULL;
    }
    // It ends with a slash.
    snprintf(path, sizeof path, "%s" REQUEST_FOLDER "/%s.plist", folder, name);
    int file = open(path, O_RDONLY | O_NOFOLLOW);
    if (file < 0)
    {
        snprintf(error, size, "Could not read %s: %s", path, strerror(errno));
        return NULL;
    }
    // Run once at most, whatever it holds.
    unlink(path);
    struct stat info;
    if (fstat(file, &info) != 0 || !S_ISREG(info.st_mode) || info.st_uid != getuid() || info.st_size > REQUEST_MAX_SIZE)
    {
        close(file);
        snprintf(error, size, "%s is not a request.", path);
        return NULL;
    }
    if (time(NULL) - info.st_mtime > REQUEST_MAX_AGE)
    {
        close(file);
        snprintf(error, size, "%s is %ld s old.", path, (long)(time(NULL) - info.st_mtime));
        return NULL;
    }
    UInt8 *data = malloc((size_t)info.st_size + 1);
    ssize_t total = 0;
    while (data && total < info.st_size)
    {
        ssize_t count = read(file, data + total, (size_t)(info.st_size - total));
        if (count < 0 && errno == EINTR)
            continue;
        if (count <= 0)
            break;
        total += count;
    }
    close(file);
    CFDataRef cf_data = data ? CFDataCreate(NULL, data, total) : NULL;
    free(data);
    CFPropertyListRef request = cf_data ? CFPropertyListCreateWithData(NULL, cf_data, kCFPropertyListImmutable, NULL, NULL) : NULL;
    if (cf_data)
        CFRelease(cf_data);
    if (!request || CFGetTypeID(request) != CFDictionaryGetTypeID())
    {
        if (request)
            CFRelease(request);
        snprintf(error, size, "%s is not a request.", path);
        return NULL;
    }
    return (CFDictionaryRef)request;
}

static CFTypeRef value(CFDictionaryRef dictionary, const char *key)
{
    CFStringRef cf_key = CFStringCreateWithCString(NULL, key, kCFStringEncodingUTF8);
    CFTypeRef result = cf_key ? CFDictionaryGetValue(dictionary, cf_key) : NULL;
    if (cf_key)
        CFRelease(cf_key);
    return result;
}

#define HOW_TO_START "Open your project from Stride Launcher, or run stride studio in its folder."

// Opens the launcher's bundle, where a version and a project are chosen; without it, says how Game Studio starts.
static int open_launcher(const char *name, const char *home)
{
    char launcher[PATH_MAX];
    snprintf(launcher, sizeof launcher, "%s/Applications/Stride Launcher.app", home);
    if (is_directory(launcher))
    {
        char *arguments[] = { "/usr/bin/open", launcher, NULL };
        if (posix_spawn(&child, arguments[0], NULL, NULL, arguments, environ) == 0)
        {
            int status;
            while (waitpid(child, &status, 0) < 0 && errno == EINTR)
                ;
            return 0;
        }
    }
    alert(name, HOW_TO_START);
    return 1;
}

static int run_game_studio(const char *name, const char *bundle_path, const char *home, int argc, char **argv)
{
    char title[512], error[2 * PATH_MAX];
    snprintf(title, sizeof title, "%s can't start", name);
    if (argc == 1)
        return open_launcher(name, home);
    if (argc != 2 || !is_request_name(argv[1]))
    {
        alert(title, HOW_TO_START);
        return 1;
    }
    CFDictionaryRef request = read_request(argv[1], error, sizeof error);
    if (!request)
    {
        alert(title, error);
        return 1;
    }

    char *program = new_string(value(request, "Program"));
    if (!program || program[0] != '/')
    {
        alert(title, "The request names no program to start.");
        return 1;
    }
    CFTypeRef list = value(request, "Arguments");
    CFIndex count = list && CFGetTypeID(list) == CFArrayGetTypeID() ? CFArrayGetCount(list) : 0;
    char **arguments = calloc((size_t)count + 2, sizeof *arguments);
    if (!arguments)
        return 1;
    size_t used = 0;
    arguments[used++] = program;
    for (CFIndex i = 0; i < count; i++)
    {
        char *argument = new_string(CFArrayGetValueAtIndex(list, i));
        if (argument)
            arguments[used++] = argument;
    }
    char *folder = new_string(value(request, "WorkingDirectory"));

    // The environment of the request, else this process's; with the variables of the bundles as this one sets them. The
    // request holds it as data: each variable NAME=value ended by a NUL byte, as values can hold what XML can't.
    CFTypeRef variables = value(request, "Environment");
    size_t inherited = 0;
    while (environ[inherited])
        inherited++;
    char *block = NULL;
    size_t given = 0;
    CFIndex length = 0;
    if (variables && CFGetTypeID(variables) == CFDataGetTypeID())
    {
        length = CFDataGetLength(variables);
        block = malloc((size_t)length + 1);
        if (!block)
            return 1;
        memcpy(block, CFDataGetBytePtr(variables), (size_t)length);
        block[length] = '\0';
        for (CFIndex i = 0; i < length; i++)
            given += block[i] == '\0';
    }
    char **environment = calloc((block ? given + 1 + inherited : inherited) + 2, sizeof *environment);
    if (!environment)
        return 1;
    size_t kept = 0;
    if (block)
    {
        for (char *variable = block; variable < block + length; variable += strlen(variable) + 1)
        {
            char *equals = strchr(variable, '=');
            if (equals && equals != variable && !is_bundle_variable(variable) && !is_launch_variable(variable))
                environment[kept++] = variable;
        }
        for (size_t i = 0; i < inherited; i++)
        {
            if (is_launch_variable(environ[i]))
                environment[kept++] = environ[i];
        }
    }
    else
    {
        for (size_t i = 0; i < inherited; i++)
        {
            if (!is_unsafe_variable(environ[i]) && !is_bundle_variable(environ[i]))
                environment[kept++] = environ[i];
        }
    }
    char game_studio_variable[PATH_MAX + 64];
    snprintf(game_studio_variable, sizeof game_studio_variable, GAME_STUDIO_VARIABLE "=%s", bundle_path);
    environment[kept++] = game_studio_variable;
    environment[kept] = NULL;
    CFRelease(request);
    return run(name, program, arguments, environment, folder);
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
    if (!has_bundle_path)
        bundle_path[0] = '\0';

    // From the user database, not from HOME, which comes from the environment.
    struct passwd *user = getpwuid(getuid());
    if (!user || !user->pw_dir)
    {
        fprintf(stderr, "stride-app-stub: no home folder\n");
        return 1;
    }
    return game_studio
        ? run_game_studio(name, bundle_path, user->pw_dir, argc, argv)
        : run_launcher(name, bundle_path, has_bundle_path, user->pw_dir, argc, argv);
}
