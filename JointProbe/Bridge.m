#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <UIKit/UIKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#include <string.h>
#include <dlfcn.h>
#include <mach/mach.h>
#include <os/proc.h>
#include <dispatch/dispatch.h>
#include <fcntl.h>
#include <unistd.h>
#include <stdio.h>
#include <stdlib.h>

// Godot owns UIApplicationMain. No other app delegate, thread or second event loop.
extern int main(int, char **);
#define API __attribute__((visibility("default"), used))
// The synthetic tone has no additional DSP plugins. FMOD owns the returned array.
API uint32_t *load_all_fmod_plugins(void *interface, uint32_t *count) {
    (void)interface;
    if (!count) return NULL;
    *count = 0;
    return calloc(1, sizeof(uint32_t));
}

// Return a stable symbol name, or NULL when every flat lookup is available.
API const char *airspire_audio_missing(void) {
    static const char *const symbols[] = {
#include "FmodSymbols.inc"
    };
    for (size_t i = 0; i < sizeof(symbols) / sizeof(symbols[0]); ++i) {
        void *address = dlsym(RTLD_DEFAULT, symbols[i]);
        if (!address || (!strcmp(symbols[i], "load_all_fmod_plugins") &&
                         address != (void *)&load_all_fmod_plugins))
            return symbols[i];
    }
    return NULL;
}

// Read all VM fields from the same snapshot. They overlap with Metal and
// managed allocations and must not be summed to estimate footprint.
static int read_vm(task_vm_info_data_t *info) {
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    return task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)info, &count) == KERN_SUCCESS &&
           count >= TASK_VM_INFO_REV1_COUNT;
}

// Read the sampler's latest value without allocating a device per trace.
static int64_t sampled_metal_bytes = -1;
API int64_t airspire_metal_bytes(void) {
    return __atomic_load_n(&sampled_metal_bytes, __ATOMIC_RELAXED);
}

API int64_t airspire_footprint(void) {
    task_vm_info_data_t info = {0};
    return read_vm(&info) ? (int64_t)info.phys_footprint : 0;
}

API int airspire_thermal_state(void) {
    return (int)NSProcessInfo.processInfo.thermalState;
}

API int64_t airspire_available_memory(void) {
    return (int64_t)os_proc_available_memory();
}

// Sample outside the Godot frame loop: a stalled frame must not hide a spike.
// One run per process, no callbacks into either managed runtime.
API void airspire_sample_boot_memory(void) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        NSURL *docs = [[NSFileManager defaultManager] URLsForDirectory:NSDocumentDirectory
                                                            inDomains:NSUserDomainMask].firstObject;
        if (!docs) return;
        NSURL *file = [docs URLByAppendingPathComponent:@"Airspire-Memory.txt"];
        int fd = open(file.fileSystemRepresentation, O_WRONLY | O_NOFOLLOW | O_APPEND | O_CREAT, 0600);
        if (fd < 0) return;
        dprintf(fd, "\nBOOT unix_seconds footprint_bytes available_bytes\n");
        static dispatch_source_t timer;
        timer = dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER, 0, 0,
                                       dispatch_get_global_queue(QOS_CLASS_UTILITY, 0));
        if (!timer) { close(fd); return; }
        // Read only driver counters. No callbacks into Godot or either managed runtime.
        id<MTLDevice> device = MTLCreateSystemDefaultDevice();
        typedef int (*MemoryStats)(int *, int *, int);
        MemoryStats stats = (MemoryStats)dlsym(RTLD_DEFAULT, "FMOD_Memory_GetStats");
        void *audioHandle = NULL;
        if (!stats) {
            // The extension may have been opened with local symbol visibility.
            // Never initialize another copy of the audio engine for profiling.
            NSString *binary = [NSBundle.mainBundle.privateFrameworksPath
                                stringByAppendingPathComponent:@"AirspireFmod.framework/AirspireFmod"];
            if (binary) audioHandle = dlopen(binary.fileSystemRepresentation, RTLD_NOLOAD | RTLD_LAZY);
            if (audioHandle) stats = (MemoryStats)dlsym(audioHandle, "FMOD_Memory_GetStats");
        }
        // Keep 5 Hz for startup, then 1 Hz for another 56 minutes of combat.
        __block int samples = 0;
        dispatch_source_set_timer(timer, DISPATCH_TIME_NOW, 200 * NSEC_PER_MSEC, 20 * NSEC_PER_MSEC);
        dispatch_source_set_event_handler(timer, ^{
            @autoreleasepool {
                double stamp = [NSDate date].timeIntervalSince1970;
                task_vm_info_data_t vm = {0};
                int valid = read_vm(&vm);
                int n = dprintf(fd, "%.3f %lld %llu\n", stamp,
                                valid ? (long long)vm.phys_footprint : 0LL, (unsigned long long)os_proc_available_memory());
                if (valid && n >= 0 && (samples >= 1200 || samples % 5 == 0))
                    n = dprintf(fd, "VM %.3f %llu %llu %llu %llu\n", stamp,
                                (unsigned long long)vm.resident_size, (unsigned long long)vm.internal,
                                (unsigned long long)vm.external, (unsigned long long)vm.compressed);
                // Missing counters stay unknown. The driver and audio figures can
                // overlap physical footprint and must not be added to it.
                long long metal = device ? (long long)device.currentAllocatedSize : -1;
                __atomic_store_n(&sampled_metal_bytes, metal, __ATOMIC_RELAXED);
                int audio = -1, high = -1;
                if (!stats || stats(&audio, &high, 0) != 0) audio = high = -1;
                if (n >= 0) n = dprintf(fd, "ENGINE %.3f %lld %d %d\n", stamp, metal, audio, high);
                if (n < 0 || ++samples == 4560) dispatch_source_cancel(timer);
                else if (samples == 1200)
                    dispatch_source_set_timer(timer, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC),
                                              NSEC_PER_SEC, 100 * NSEC_PER_MSEC);
            }
        });
        dispatch_source_set_cancel_handler(timer, ^{
            if (audioHandle) dlclose(audioHandle);
            close(fd);
            timer = nil;
        });
        dispatch_resume(timer);
    });
}

// The build selects Mod Lab. Keep the two stock app IDs reserved for their saves.
API int airspire_mod_lab(void) {
#if AIRSPIRE_BUILD_MOD_LAB
    NSString *identifier = NSBundle.mainBundle.bundleIdentifier;
    if (!identifier.length || [identifier isEqualToString:@"app.airspire.jointprobe"] ||
        [identifier isEqualToString:@"app.airspire.jointprobe.universal"]) return -1;
    return 1;
#else
    return 0;
#endif
}

API int airspire_start(void) {
    // Resolve the current app container on each launch, before starting Godot.
    NSURL *documents = [[NSFileManager defaultManager] URLsForDirectory:NSDocumentDirectory
                                                            inDomains:NSUserDomainMask].firstObject;
    if (documents.fileSystemRepresentation)
        setenv("AIRSPIRE_DOCUMENTS", documents.fileSystemRepresentation, 1);
    // Promote the already loaded engine so the FMOD dynamic lookup can see its callback.
    Dl_info image;
    if (dladdr((void *)&airspire_start, &image))
        dlopen(image.dli_fname, RTLD_NOW | RTLD_GLOBAL);
    char *argv[] = {strdup(NSBundle.mainBundle.executablePath.fileSystemRepresentation),
                    strdup("--force-steam=off"), strdup("--nomods"), NULL};
    int code = main(3, argv);
    for (int i = 0; i < 3; ++i) free(argv[i]);
    return code;
}

// Synchronous request on the UI thread. No managed references or delegates cross runtimes.
typedef int (*SceneMove)(int);
static SceneMove activeMove;
API int airspire_move(int x) {
    if (!NSThread.isMainThread || !activeMove || (x != 32 && x != 96)) return -1;
    SceneMove move = activeMove;
    activeMove = NULL;
    return move(x);
}

API int airspire_request(int input, int mode, char *output, int capacity, SceneMove move) {
    if (!NSThread.isMainThread || !output || capacity < 2 ||
        (input != 8 && input != 9) || (mode < 0 || mode > 11 || (mode >= 2 && input != 8)) ||
        (mode == 11 && airspire_mod_lab() != 1))
        return -1;
    @autoreleasepool {
        if (mode == 10) airspire_sample_boot_memory();
        NSMutableDictionary *request = [@{@"input": @(input), @"mode": @(mode)} mutableCopy];
        if (activeMove) return -4;
        activeMove = mode == 1 ? move : NULL;
        @try {
            [NSNotificationCenter.defaultCenter postNotificationName:@"Airspire.Probe.Request" object:request];
        } @finally {
            activeMove = NULL;
        }
        NSString *text = request[@"text"];
        if (!text || !request[@"value"]) return -2;
        if (strlcpy(output, text.UTF8String, (size_t)capacity) >= (size_t)capacity) return -3;
        return [request[@"value"] intValue];
    }
}

static UIWindow *airspire_active_window(void) {
    UIApplication *application = UIApplication.sharedApplication;
    for (UIScene *scene in application.connectedScenes) {
        if (![scene isKindOfClass:UIWindowScene.class] || scene.activationState != UISceneActivationStateForegroundActive) continue;
        for (UIWindow *window in ((UIWindowScene *)scene).windows)
            if (window.isKeyWindow) return window;
    }
    // The pinned Godot engine can also own a legacy app-delegate window.
    return application.delegate.window;
}

API int airspire_phone_landscape(int request) {
    if (!NSThread.isMainThread || UIDevice.currentDevice.userInterfaceIdiom != UIUserInterfaceIdiomPhone) return 0;
    if (!request) return 1;
    UIWindowScene *scene = airspire_active_window().windowScene;
    if (!scene) return 0; // Godot still sets the view controller's landscape mask.
    UIWindowSceneGeometryPreferencesIOS *preferences = [[UIWindowSceneGeometryPreferencesIOS alloc]
        initWithInterfaceOrientations:UIInterfaceOrientationMaskLandscape];
    [scene requestGeometryUpdateWithPreferences:preferences errorHandler:^(NSError *error) {
        NSLog(@"Airspire orientation request failed (%@ %ld)", error.domain, (long)error.code);
    }];
    return 1;
}

// Only the selected inputs cross into our container.
enum DocumentStatus { DocumentIdle, DocumentPicking, DocumentCopying, DocumentReady, DocumentCancelled, DocumentFailed };
enum DocumentOperation { PickGame = 1, ImportSave, ExportSave, ImportMod };
static enum DocumentStatus documentStatus;
static NSString *documentMessage;

static BOOL import_item_type(NSURL *url, NSURLResourceKey expected) {
    NSDictionary *values = [url resourceValuesForKeys:@[expected, NSURLIsSymbolicLinkKey] error:NULL];
    return [values[expected] boolValue] && ![values[NSURLIsSymbolicLinkKey] boolValue];
}

static NSString *copy_game_inputs(NSURL *source, NSURL *destination) {
    NSFileManager *files = NSFileManager.defaultManager;
    NSArray<NSString *> *inputs = @[@"release_info.json", @"data_sts2_windows_x86_64/sts2.dll", @"SlayTheSpire2.pck"];
    NSString *data = [inputs[1] stringByDeletingLastPathComponent];
    if (!import_item_type(source, NSURLIsDirectoryKey)) return @"Choose the game folder";
    if (![files createDirectoryAtURL:destination withIntermediateDirectories:NO attributes:nil error:NULL])
        return @"Cannot create temporary import folder";
    if (![files createDirectoryAtURL:[destination URLByAppendingPathComponent:data isDirectory:YES]
        withIntermediateDirectories:NO attributes:nil error:NULL]) return @"Cannot create temporary import folder";

    for (NSString *name in inputs) {
        NSURL *file = [source URLByAppendingPathComponent:name isDirectory:NO];
        NSURL *target = [destination URLByAppendingPathComponent:name isDirectory:NO];
        NSError *coordinationError = nil;
        __block NSString *failure = nil;
        NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
        [coordinator coordinateReadingItemAtURL:file options:0 error:&coordinationError byAccessor:^(NSURL *readable) {
            if (([name containsString:@"/"] &&
                 !import_item_type(readable.URLByDeletingLastPathComponent, NSURLIsDirectoryKey)) ||
                !import_item_type(readable, NSURLIsRegularFileKey)) {
                failure = [@"Cannot read " stringByAppendingString:name];
                return;
            }
            if (![files copyItemAtURL:readable toURL:target error:NULL])
                failure = [@"Cannot copy " stringByAppendingString:name];
        }];
        if (coordinationError.code == NSFileNoSuchFileError || coordinationError.code == NSFileReadNoSuchFileError)
            return [@"MISSING " stringByAppendingString:name];
        if (coordinationError) return [@"Cannot read " stringByAppendingString:name];
        if (failure) return failure;
    }
    return nil;
}

static NSString *copy_import_zip(NSURL *source, NSURL *target, BOOL mod) {
    if ([source.pathExtension caseInsensitiveCompare:@"zip"] != NSOrderedSame)
        return mod ? @"Choose a Mod ZIP." : @"Choose a save ZIP";
    NSError *error = nil;
    NSString *badRead = mod ? @"Could not read selected Mod ZIP." : @"Could not read selected save ZIP";
    __block NSString *failure = badRead;
    NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
    [coordinator coordinateReadingItemAtURL:source options:0 error:&error byAccessor:^(NSURL *readable) {
        if (!import_item_type(readable, NSURLIsRegularFileKey)) return;
        NSDictionary *values = [readable resourceValuesForKeys:@[NSURLFileSizeKey] error:NULL];
        NSNumber *size = values[NSURLFileSizeKey];
        if (!size) return;
        if (size.unsignedLongLongValue > ((mod ? 128ULL : 272ULL) << 20)) {
            failure = mod ? @"Local Mod ZIP exceeds 128 MiB." : @"Save ZIP is too large";
            return;
        }
        if ([NSFileManager.defaultManager copyItemAtURL:readable toURL:target error:NULL]) failure = nil;
        else failure = mod ? @"Could not copy selected Mod ZIP." : @"Could not copy selected save ZIP";
    }];
    return error ? badRead : failure;
}

@interface AirspireDocumentPicker : NSObject <UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate>
@property(nonatomic, strong) NSURL *file;
@property(nonatomic) enum DocumentOperation operation;
@end

static AirspireDocumentPicker *documentPicker;

static void finish_document(enum DocumentStatus status, NSString *message) {
    documentMessage = message;
    documentStatus = status;
    documentPicker = nil;
}

@implementation AirspireDocumentPicker
- (void)documentPicker:(UIDocumentPickerViewController *)controller didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    if (documentStatus != DocumentPicking) return;
    if (self.operation == ExportSave) {
        finish_document(urls.count ? DocumentReady : DocumentCancelled, nil);
        return;
    }
    NSURL *source = urls.firstObject;
    if (!source.isFileURL) { finish_document(DocumentCancelled, nil); return; }
    documentStatus = DocumentCopying;
    NSURL *destination = self.file;
    enum DocumentOperation operation = self.operation;
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        BOOL scoped = [source startAccessingSecurityScopedResource];
        NSString *failure = operation == PickGame ? copy_game_inputs(source, destination) :
            copy_import_zip(source, destination, operation == ImportMod);
        if (scoped) [source stopAccessingSecurityScopedResource];
        dispatch_async(dispatch_get_main_queue(), ^{
            finish_document(failure ? DocumentFailed : DocumentReady, failure);
        });
    });
}

- (void)documentPickerWasCancelled:(UIDocumentPickerViewController *)controller {
    if (documentStatus == DocumentPicking) finish_document(DocumentCancelled, nil);
}

- (void)presentationControllerDidDismiss:(UIPresentationController *)presentationController {
    if (documentStatus == DocumentPicking) finish_document(DocumentCancelled, nil);
}
@end

API int airspire_documents(enum DocumentOperation operation, const char *path, char *message, int capacity) {
    if (!NSThread.isMainThread) return -1;
    if (!path) {
        enum DocumentStatus result = documentStatus;
        if (result >= DocumentReady) {
            if (message && capacity > 0) strlcpy(message, documentMessage.UTF8String ?: "", (size_t)capacity);
            documentMessage = nil;
            documentStatus = DocumentIdle;
        }
        return result;
    }
    if (documentStatus != DocumentIdle || operation < PickGame || operation > ImportMod) return -1;
    if (operation == ImportMod && airspire_mod_lab() != 1)
        return -1;
    NSString *name = [NSString stringWithUTF8String:path];
    NSURL *documents = [NSFileManager.defaultManager URLsForDirectory:NSDocumentDirectory inDomains:NSUserDomainMask].firstObject;
    if (!documents || !name) return -1;
    NSURL *file;
    if (operation == PickGame) {
        if (![name hasPrefix:@".Airspire-import-"] || ![name isEqualToString:name.lastPathComponent]) return -1;
        file = [documents URLByAppendingPathComponent:name isDirectory:YES];
    } else {
        if (!name.isAbsolutePath || [name.pathExtension caseInsensitiveCompare:@"zip"] != NSOrderedSame) return -1;
        file = [NSURL fileURLWithPath:name isDirectory:NO];
    }
    UIViewController *presenter = airspire_active_window().rootViewController;
    if (!presenter || presenter.presentedViewController) return -1;
    documentPicker = [AirspireDocumentPicker new];
    documentPicker.file = file;
    documentPicker.operation = operation;
    UIDocumentPickerViewController *picker;
    if (operation == ExportSave)
        picker = [[UIDocumentPickerViewController alloc] initForExportingURLs:@[file] asCopy:YES];
    else {
        UTType *type = operation == PickGame ? UTTypeFolder : UTTypeZIP;
        picker = [[UIDocumentPickerViewController alloc] initForOpeningContentTypes:@[type] asCopy:NO];
    }
    picker.delegate = documentPicker;
    picker.directoryURL = documents;
    documentStatus = DocumentPicking;
    [presenter presentViewController:picker animated:YES completion:nil];
    picker.presentationController.delegate = documentPicker;
    return documentStatus;
}
