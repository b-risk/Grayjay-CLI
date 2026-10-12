// Minimal Grayjay plugin surface. The fixture only needs `enable` to satisfy the
// engine's plugin init/enable path, plus a couple of stubs so it looks like a source.
source.enable = function (config, settings, savedState) {
  source.config = config;
  source.settings = settings;
  source.savedState = savedState;
};

source.getHome = function () {
  return new VideoPager([], false);
};

source.search = function () {
  return new VideoPager([], false);
};
