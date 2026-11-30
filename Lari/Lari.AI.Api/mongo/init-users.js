// One-shot, idempotent user setup for the bundled MongoDB. Run by the `mongo-init` service (Compose) and by the
// mongodb-init hook Job (Helm) as root, on a fresh data volume AND on an existing one (docker-entrypoint-initdb.d only
// runs on an empty volume, so it cannot be the mechanism). Creates, or updates (rotating the password), two users:
//   - the application user (MONGO_APP_USER, default lari_app) in the application database with readWrite + dbAdmin on
//     that database only: it cannot create users, cannot touch other databases and has no cluster privileges;
//   - the backup user (MONGO_BACKUP_USER, default lari_backup) in `admin` with the built-in backup and restore roles;
// and, only when MONGO_MONITOR_PASSWORD is set (the optional MongoDB exporter of the Grafana dashboards), a third:
//   - the monitoring user (MONGO_MONITOR_USER, default lari_monitor) in `admin` with the built-in clusterMonitor role: it reads server
//     statistics and nothing else.
// Credentials come from the environment (never from the command line): MONGO_ROOT_USER, MONGO_ROOT_PASSWORD,
// MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, and optionally MONGO_DATABASE, MONGO_APP_USER, MONGO_BACKUP_USER, MONGO_MONITOR_USER and
// MONGO_MONITOR_PASSWORD.
const env = process.env;
function required(name) {
    const value = env[name];
    if (!value) { print(`mongo-init: ${name} is not set`); quit(2); }
    return value;
}
const rootUser = env.MONGO_ROOT_USER || "root";
const appDb = env.MONGO_DATABASE || "lari";
const appUser = env.MONGO_APP_USER || "lari_app";
const backupUser = env.MONGO_BACKUP_USER || "lari_backup";
const monitorUser = env.MONGO_MONITOR_USER || "lari_monitor";

const admin = db.getSiblingDB("admin");
if (!admin.auth(rootUser, required("MONGO_ROOT_PASSWORD"))) { print("mongo-init: the root credentials were rejected"); quit(3); }

function ensureUser(databaseName, user, password, roles) {
    const target = db.getSiblingDB(databaseName);
    if (target.getUser(user)) {
        target.updateUser(user, { pwd: password, roles });
        print(`mongo-init: updated ${user} on ${databaseName}`);
    } else {
        target.createUser({ user, pwd: password, roles });
        print(`mongo-init: created ${user} on ${databaseName}`);
    }
}

ensureUser(appDb, appUser, required("MONGO_APP_PASSWORD"), [{ role: "readWrite", db: appDb }, { role: "dbAdmin", db: appDb }]);
ensureUser("admin", backupUser, required("MONGO_BACKUP_PASSWORD"), [{ role: "backup", db: "admin" }, { role: "restore", db: "admin" }]);
if (env.MONGO_MONITOR_PASSWORD) {
    ensureUser("admin", monitorUser, env.MONGO_MONITOR_PASSWORD, [{ role: "clusterMonitor", db: "admin" }]);
}
