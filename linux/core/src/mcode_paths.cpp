#include <set>

#include "agentspeed/fs_util.hpp"
#include "agentspeed/location_lists.hpp"
#include "agentspeed/mcode.hpp"
#include "agentspeed/path_text.hpp"
#include "agentspeed/text.hpp"

namespace agentspeed::mcode {

namespace {

std::optional<std::string> trimmedVariable(const std::function<std::optional<std::string>(const std::string&)>& environment,
                                           const std::string& name) {
    auto value = environment(name);
    if (!value) return std::nullopt;
    auto stripped = text::strip(*value);
    if (stripped.empty()) return std::nullopt;
    return stripped;
}

}  // namespace

std::string automaticDataDir(const std::function<std::optional<std::string>(const std::string&)>& environment,
                             const std::string& home) {
    for (const char* name : {"MINIMAX_DATA_DIR", "MAVIS_DATA_DIR"}) {
        if (auto overridden = trimmedVariable(environment, name)) return *overridden;
    }
    return fsx::join(home, ".minimax");
}

std::string automaticDatabase(const std::function<std::optional<std::string>(const std::string&)>& environment,
                              const std::string& home) {
    return fsx::join(fsx::join(fsx::join(automaticDataDir(environment, home), "v2"), "sqlite"), kDatabaseName);
}

bool isDatabaseFile(const std::string& path) { return !path.empty() && fsx::isPlainFile(path); }

std::optional<std::string> databaseOf(const std::string& path) {
    if (path.empty()) return std::nullopt;
    if (isDatabaseFile(path) && fsx::equalsNoCase(path_text::basename(path), kDatabaseName)) return path;
    for (const auto& candidate : {
             fsx::join(path, kDatabaseName),
             fsx::join(fsx::join(path, "sqlite"), kDatabaseName),
             fsx::join(fsx::join(fsx::join(path, "v2"), "sqlite"), kDatabaseName),
         }) {
        if (isDatabaseFile(candidate)) return candidate;
    }
    return std::nullopt;
}

std::string canonicalDatabasePath(const std::string& path) {
    const auto base = path_text::basename(path);
    if (fsx::equalsNoCase(base, kDatabaseName)) return path;
    if (fsx::equalsNoCase(base, "sqlite")) return fsx::join(path, kDatabaseName);
    if (fsx::equalsNoCase(base, "v2")) return fsx::join(fsx::join(path, "sqlite"), kDatabaseName);
    return fsx::join(fsx::join(fsx::join(path, "v2"), "sqlite"), kDatabaseName);
}

std::optional<std::string> Root::databaseNow() const {
    if (!isDatabase) return databaseOf(path);
    return isDatabaseFile(path) ? std::optional<std::string>(path) : std::nullopt;
}

std::string Root::locationKey() const {
    return resolvedPath(databaseNow().value_or(isDatabase ? path : canonicalDatabasePath(path)));
}

std::string Root::displayFolder() const {
    if (isDatabase || fsx::equalsNoCase(path_text::basename(path), kDatabaseName)) return fsx::parentOf(path);
    return path;
}

std::vector<std::string> databases(const std::vector<Root>& roots) {
    std::set<std::string> seen;
    std::vector<std::string> out;
    for (const auto& root : roots) {
        auto database = root.databaseNow();
        if (database && seen.insert(resolvedPath(*database)).second) out.push_back(std::move(*database));
    }
    return out;
}

std::string displayRoot(const std::vector<Root>& roots) {
    for (const auto& root : roots) {
        if (root.databaseNow()) return root.displayFolder();
    }
    return roots.empty() ? std::string() : roots.front().displayFolder();
}

}  // namespace agentspeed::mcode
