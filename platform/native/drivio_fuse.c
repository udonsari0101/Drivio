#define _GNU_SOURCE
#define _FILE_OFFSET_BITS 64
#if defined(__APPLE__)
#define FUSE_USE_VERSION 26
#else
#define FUSE_USE_VERSION 32
#endif
#include <fuse.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <unistd.h>

#define EXPORT __attribute__((visibility("default")))
#define DRIVIO_ABI 4

/* The managed side uses this small ABI instead of OS-dependent fuse/stat structs. */
enum operation {
    OP_INIT = 1, OP_LOOKUP, OP_OPEN, OP_CREATE, OP_READ, OP_WRITE,
    OP_FLUSH, OP_RELEASE, OP_LIST, OP_MKDIR, OP_REMOVE, OP_RENAME,
    OP_TRUNCATE, OP_SET_TIMES, OP_SPACE, OP_SET_MODE
};
enum status {
    DNS_NOT_FOUND = 1, DNS_EXISTS, DNS_INVALID, DNS_NAME_TOO_LONG,
    DNS_NOT_DIRECTORY, DNS_IS_DIRECTORY, DNS_DENIED, DNS_BUSY, DNS_NOT_EMPTY,
    DNS_READ_ONLY, DNS_FULL, DNS_TOO_LARGE, DNS_BAD_HANDLE, DNS_NOT_SUPPORTED,
    DNS_CANCELLED, DNS_TIMEOUT, DNS_IO, DNS_OFFLINE, DNS_RESOURCE, DNS_RETRY,
    DNS_QUOTA, DNS_TOO_MANY_FILES, DNS_CROSS_DEVICE
};
enum request_flags {
    OPEN_READ = 1, OPEN_WRITE = 2, OPEN_APPEND = 4, OPEN_TRUNCATE = 8,
    OPEN_DIRECTORY = 16, OPEN_EXCLUSIVE = 32, OPEN_SYNC = 64,
    RENAME_NO_REPLACE = 1
};
struct request {
    int32_t operation;
    int32_t pid;
    const char *path;
    const char *target;
    void *data;
    uint64_t handle;
    int64_t offset;
    int64_t length;
    int32_t flags;
};
struct attributes {
    int64_t size, allocation, access_seconds, write_seconds, change_seconds;
    uint64_t inode;
    int32_t directory, read_only, mode;
};
struct fs_space {
    int64_t total, free;
    int32_t allocation_unit, name_limit;
};
struct file_times {
    int64_t access_seconds, access_nanos, write_seconds, write_nanos;
};
struct directory_sink {
    void *buffer;
    fuse_fill_dir_t fill;
};
typedef int32_t (*dispatcher)(void *, struct request *);
struct mount {
    struct fuse *fuse;
#if defined(__APPLE__)
    struct fuse_chan *channel;
#endif
    char *path;
    dispatcher dispatch;
    void *managed;
    uid_t uid;
    gid_t gid;
};

static int kernel_status(int result)
{
    if (result >= 0)
        return result;
    switch (-result) {
    case DNS_NOT_FOUND: return -ENOENT;
    case DNS_EXISTS: return -EEXIST;
    case DNS_INVALID: return -EINVAL;
    case DNS_NAME_TOO_LONG: return -ENAMETOOLONG;
    case DNS_NOT_DIRECTORY: return -ENOTDIR;
    case DNS_IS_DIRECTORY: return -EISDIR;
    case DNS_DENIED: return -EACCES;
    case DNS_BUSY: return -EBUSY;
    case DNS_NOT_EMPTY: return -ENOTEMPTY;
    case DNS_READ_ONLY: return -EROFS;
    case DNS_FULL: return -ENOSPC;
    case DNS_TOO_LARGE: return -EFBIG;
    case DNS_BAD_HANDLE: return -EBADF;
    case DNS_NOT_SUPPORTED: return -EOPNOTSUPP;
    case DNS_CANCELLED: return -EINTR;
    case DNS_TIMEOUT: return -ETIMEDOUT;
    case DNS_OFFLINE: return -ENETDOWN;
    case DNS_RESOURCE: return -ENOMEM;
    case DNS_RETRY: return -EAGAIN;
    case DNS_QUOTA: return -EDQUOT;
    case DNS_TOO_MANY_FILES: return -EMFILE;
    case DNS_CROSS_DEVICE: return -EXDEV;
    default: return -EIO;
    }
}

static int call(struct request request)
{
    struct fuse_context *context = fuse_get_context();
    struct mount *mount = context->private_data;
    request.pid = (int32_t)context->pid;
    return kernel_status(mount->dispatch(mount->managed, &request));
}

static void stat_from_info(struct stat *stat, const struct attributes *info, const struct mount *mount)
{
    memset(stat, 0, sizeof(*stat));
    stat->st_mode = (info->directory ? S_IFDIR : S_IFREG) | (info->mode & 0777);
    if (info->read_only)
        stat->st_mode &= ~0222;
    stat->st_nlink = info->directory ? 2 : 1;
    stat->st_size = info->size;
    stat->st_blocks = info->allocation / 512 + (info->allocation % 512 != 0);
    stat->st_blksize = 4096;
    stat->st_ino = info->inode;
    stat->st_uid = mount->uid;
    stat->st_gid = mount->gid;
    stat->st_atime = info->access_seconds;
    stat->st_mtime = info->write_seconds;
    stat->st_ctime = info->change_seconds;
}

static int stat_handle(const char *path, struct stat *stat, struct fuse_file_info *fi)
{
    struct attributes result;
    int status = call((struct request){
        .operation = OP_LOOKUP, .path = path, .data = &result, .handle = fi ? fi->fh : 0
    });
    if (status == 0)
        stat_from_info(stat, &result, fuse_get_context()->private_data);
    return status;
}

#if defined(__APPLE__)
static int get_attributes(const char *path, struct stat *stat)
{
    return stat_handle(path, stat, NULL);
}
#else
static int get_attributes(const char *path, struct stat *stat, struct fuse_file_info *fi)
{
    return stat_handle(path, stat, fi);
}
#endif

static int open_handle(const char *path, struct fuse_file_info *fi, int operation, int flags)
{
    int access = fi->flags & O_ACCMODE;
    if (access == O_RDONLY || access == O_RDWR)
        flags |= OPEN_READ;
    if (access == O_WRONLY || access == O_RDWR)
        flags |= OPEN_WRITE;
    if (fi->flags & O_APPEND)
        flags |= OPEN_APPEND;
    if (fi->flags & O_TRUNC)
        flags |= OPEN_TRUNCATE;
    if (fi->flags & O_EXCL)
        flags |= OPEN_EXCLUSIVE;
    if (fi->flags & O_SYNC)
        flags |= OPEN_SYNC;
    uint64_t handle = 0;
    int status = call((struct request){.operation = operation, .path = path, .data = &handle, .flags = flags});
    if (status == 0) {
        fi->fh = handle;
        /* Content goes through the shared range cache and process-policy check for every handle. */
        if (!(flags & OPEN_DIRECTORY))
            fi->direct_io = 1;
    }
    return status;
}

static int open_file(const char *path, struct fuse_file_info *fi)
{
    return open_handle(path, fi, OP_OPEN, 0);
}

static int create_file(const char *path, mode_t mode, struct fuse_file_info *fi)
{
    (void)mode;
    return open_handle(path, fi, OP_CREATE, 0);
}

static int open_directory(const char *path, struct fuse_file_info *fi)
{
    return open_handle(path, fi, OP_OPEN, OPEN_DIRECTORY);
}

static int read_file(const char *path, char *buffer, size_t count, off_t offset, struct fuse_file_info *fi)
{
    if (count > INT_MAX)
        return -EINVAL;
    return call((struct request){.operation = OP_READ, .path = path, .data = buffer,
        .handle = fi->fh, .offset = offset, .length = (int64_t)count});
}

static int write_file(const char *path, const char *buffer, size_t count, off_t offset, struct fuse_file_info *fi)
{
    if (count > INT_MAX)
        return -EINVAL;
    return call((struct request){.operation = OP_WRITE, .path = path, .data = (void *)buffer,
        .handle = fi->fh, .offset = offset, .length = (int64_t)count});
}

static int release_handle(const char *path, struct fuse_file_info *fi)
{
    return call((struct request){.operation = OP_RELEASE, .path = path, .handle = fi->fh});
}

static int flush_file(const char *path, struct fuse_file_info *fi)
{
    return call((struct request){.operation = OP_FLUSH, .path = path, .handle = fi->fh});
}

static int sync_file(const char *path, int datasync, struct fuse_file_info *fi)
{
    (void)datasync;
    return call((struct request){.operation = OP_FLUSH, .path = path, .handle = fi->fh, .flags = OPEN_SYNC});
}

#if !defined(__APPLE__)
static int read_directory(const char *path, void *buffer, fuse_fill_dir_t fill, off_t offset,
    struct fuse_file_info *fi, enum fuse_readdir_flags flags)
#else
static int read_directory(const char *path, void *buffer, fuse_fill_dir_t fill, off_t offset, struct fuse_file_info *fi)
#endif
{
#if !defined(__APPLE__)
    (void)flags;
#endif
    struct directory_sink sink = {.buffer = buffer, .fill = fill};
    return call((struct request){.operation = OP_LIST, .path = path, .data = &sink, .handle = fi->fh, .offset = offset});
}

EXPORT int drivio_fuse_fill(struct directory_sink *sink, const char *name, int64_t offset)
{
#if defined(__APPLE__)
    return sink->fill(sink->buffer, name, NULL, (off_t)offset);
#else
    return sink->fill(sink->buffer, name, NULL, (off_t)offset, 0);
#endif
}

static int make_directory(const char *path, mode_t mode)
{
    (void)mode;
    return call((struct request){.operation = OP_MKDIR, .path = path});
}

static int unlink_file(const char *path)
{
    return call((struct request){.operation = OP_REMOVE, .path = path});
}

static int remove_directory(const char *path)
{
    return call((struct request){.operation = OP_REMOVE, .path = path, .flags = OPEN_DIRECTORY});
}

#if defined(__APPLE__)
static int rename_item(const char *path, const char *target)
{
    const unsigned int flags = 0;
#else
static int rename_item(const char *path, const char *target, unsigned int flags)
{
    if (flags & ~1U)
        return -EOPNOTSUPP;
#endif
    return call((struct request){.operation = OP_RENAME, .path = path, .target = target,
        .flags = flags & 1U ? RENAME_NO_REPLACE : 0});
}

static int set_size(const char *path, off_t size, struct fuse_file_info *fi)
{
    return call((struct request){.operation = OP_TRUNCATE, .path = path, .length = size, .handle = fi ? fi->fh : 0});
}

#if defined(__APPLE__)
static int truncate_file(const char *path, off_t size)
{
    return set_size(path, size, NULL);
}

static int set_times(const char *path, const struct timespec values[2])
{
    struct fuse_file_info *fi = NULL;
#else
static int set_times(const char *path, const struct timespec values[2], struct fuse_file_info *fi)
{
#endif
    struct file_times times = {0, -1, 0, -1};
    if (values != NULL) {
        times.access_seconds = values[0].tv_sec;
        times.write_seconds = values[1].tv_sec;
        times.access_nanos = values[0].tv_nsec == UTIME_NOW ? -1 :
            (values[0].tv_nsec == UTIME_OMIT ? -2 : values[0].tv_nsec);
        times.write_nanos = values[1].tv_nsec == UTIME_NOW ? -1 :
            (values[1].tv_nsec == UTIME_OMIT ? -2 : values[1].tv_nsec);
    }
    return call((struct request){.operation = OP_SET_TIMES, .path = path, .data = &times, .handle = fi ? fi->fh : 0});
}

#if defined(__APPLE__)
static int set_mode(const char *path, mode_t mode)
{
    struct fuse_file_info *fi = NULL;
#else
static int set_mode(const char *path, mode_t mode, struct fuse_file_info *fi)
{
#endif
    return call((struct request){.operation = OP_SET_MODE, .path = path, .length = mode & 07777,
        .handle = fi ? fi->fh : 0});
}

static int get_space(const char *path, struct statvfs *stat)
{
    struct fs_space info;
    int status = call((struct request){.operation = OP_SPACE, .path = path, .data = &info});
    if (status == 0) {
        memset(stat, 0, sizeof(*stat));
        stat->f_bsize = stat->f_frsize = (unsigned long)info.allocation_unit;
        stat->f_blocks = (fsblkcnt_t)(info.total / info.allocation_unit);
        stat->f_bavail = stat->f_bfree = (fsblkcnt_t)(info.free / info.allocation_unit);
        stat->f_namemax = (unsigned long)info.name_limit;
    }
    return status;
}

#if defined(__APPLE__)
static void *start_filesystem(struct fuse_conn_info *connection)
{
#else
static void *start_filesystem(struct fuse_conn_info *connection, struct fuse_config *config)
{
    config->entry_timeout = 1.0;
    config->attr_timeout = 1.0;
    config->negative_timeout = 0;
    /* Keep conflicts in the VFS instead of renaming live remote files to .fuse_hidden. */
    config->hard_remove = 1;
    /* File-handle callbacks do not need a path. RELEASE must be able to
       finish even while unlink or rename holds the path lock. */
    config->nullpath_ok = 1;
#endif
    (void)connection;
    struct mount *mount = fuse_get_context()->private_data;
    call((struct request){.operation = OP_INIT});
    return mount;
}

static const struct fuse_operations operations = {
    .init = start_filesystem,
    .getattr = get_attributes,
    .open = open_file, .create = create_file, .read = read_file, .write = write_file,
    .flush = flush_file, .fsync = sync_file, .release = release_handle,
    .opendir = open_directory, .readdir = read_directory, .releasedir = release_handle,
    .mkdir = make_directory, .unlink = unlink_file, .rmdir = remove_directory, .rename = rename_item,
#if defined(__APPLE__)
    .truncate = truncate_file, .ftruncate = set_size, .fgetattr = stat_handle,
#else
    .truncate = set_size,
#endif
    .chmod = set_mode, .utimens = set_times, .statfs = get_space
};

EXPORT int drivio_fuse_abi(void) { return DRIVIO_ABI; }
EXPORT int drivio_fuse_version(void) { return fuse_version(); }

EXPORT struct mount *drivio_fuse_open(const char *path, int read_only, char *mac_options, dispatcher dispatch,
                                      void *managed, int *system_error)
{
    struct mount *mount = calloc(1, sizeof(*mount));
    *system_error = 0;
    if (mount == NULL) {
        *system_error = ENOMEM;
        return NULL;
    }
    mount->path = strdup(path);
    if (mount->path == NULL) {
        *system_error = ENOMEM;
        free(mount);
        return NULL;
    }
    mount->dispatch = dispatch;
    mount->managed = managed;
    mount->uid = getuid();
    mount->gid = getgid();
#if defined(__APPLE__)
    char *options = read_only ? "ro,default_permissions,hard_remove" : "default_permissions,hard_remove";
    char *argv[] = {"drivio", "-o", options, "-o", mac_options == NULL ? "volname=Drivio" : mac_options, NULL};
#else
    (void)mac_options;
    char *options = read_only ? "ro,default_permissions,fsname=Drivio,subtype=drivio" : "default_permissions,fsname=Drivio,subtype=drivio";
    char *argv[] = {"drivio", "-o", options, NULL};
#endif
    struct fuse_args args = FUSE_ARGS_INIT((int)(sizeof(argv) / sizeof(argv[0]) - 1), argv);
    errno = 0;
#if defined(__APPLE__)
    mount->channel = fuse_mount(path, &args);
    if (mount->channel != NULL)
        mount->fuse = fuse_new(mount->channel, &args, &operations, sizeof(operations), mount);
    if (mount->fuse == NULL && mount->channel != NULL)
        fuse_unmount(path, mount->channel);
#else
    mount->fuse = fuse_new(&args, &operations, sizeof(operations), mount);
    if (mount->fuse != NULL && fuse_mount(mount->fuse, path) != 0) {
        int saved = errno;
        fuse_destroy(mount->fuse);
        mount->fuse = NULL;
        errno = saved;
    }
#endif
    *system_error = errno;
    fuse_opt_free_args(&args);
    if (mount->fuse != NULL)
        return mount;
    free(mount->path);
    free(mount);
    return NULL;
}

EXPORT int drivio_fuse_run(struct mount *mount)
{
#if defined(__APPLE__)
    return fuse_loop_mt(mount->fuse);
#else
    struct fuse_loop_config config = {.clone_fd = 0, .max_idle_threads = 10};
    return fuse_loop_mt(mount->fuse, &config);
#endif
}

#if defined(__APPLE__)
/* darwin's unmount syscall preserves the request loop and returns an actionable errno. */
#include <sys/mount.h>
EXPORT int drivio_fuse_darwin_detach(struct mount *mount, int force)
{
    return unmount(mount->path, force ? MNT_FORCE : 0) == 0 ? 0 : errno;
}
#endif

EXPORT void drivio_fuse_force_detach(struct mount *mount)
{
#if defined(__APPLE__)
    if (mount->channel != NULL) {
        fuse_unmount(mount->path, mount->channel);
        mount->channel = NULL;
    }
#else
    fuse_unmount(mount->fuse);
#endif
}

EXPORT void drivio_fuse_destroy(struct mount *mount)
{
    drivio_fuse_force_detach(mount);
    fuse_destroy(mount->fuse);
    free(mount->path);
    free(mount);
}
