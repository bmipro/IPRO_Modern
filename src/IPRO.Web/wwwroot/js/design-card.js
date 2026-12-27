// 808 (decision 83): My Website's design card shows the same small drawing as the gallery and the builder.
(function () {
  "use strict";
  if (!window.IproDesignPicture) return;
  document.querySelectorAll("[data-design-picture]").forEach((holder) => {
    try {
      const item = JSON.parse(holder.getAttribute("data-design-picture") || "null");
      if (item && item.look) holder.innerHTML = window.IproDesignPicture.picture(item);
    } catch { /* no picture: the card still says the design's name */ }
  });
})();
