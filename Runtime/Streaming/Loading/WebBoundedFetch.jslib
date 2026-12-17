// SPDX-License-Identifier: MIT
mergeInto(LibraryManager.library, {
  $GsplatBoundedFetchState: { next: 1, reads: {} },

  GsplatBoundedFetchBegin__deps: ['$GsplatBoundedFetchState'],
  GsplatBoundedFetchBegin: function(address, destination, maximum) {
    var table = GsplatBoundedFetchState;
    var id = table.next++;
    if (typeof fetch !== 'function' || typeof AbortController !== 'function') {
      table.reads[id] = { active:true, state:6, length:0, status:0, controller:null, timer:null };
      return id;
    }
    var controller = new AbortController();
    var read = table.reads[id] = { active:true, state:0, length:0, status:0, controller:controller, timer:null };
    var limit = Math.min(65536, maximum);
    function terminal(state) {
      if (!read.active || read.state !== 0) return;
      read.state = state;
      clearTimeout(read.timer);
      if (state !== 1) controller.abort();
    }
    read.timer = setTimeout(function() { terminal(4); }, 60000);

    // Unity 6.3's Web UWR loader preallocates the advertised Content-Length and retains
    // trailing chunks *before* DownloadHandler can enforce an upper bound. BYOB always
    // lends at most one fixed-size buffer to fetch, and no JS array stores the whole reply.
    fetch(UTF8ToString(address), { method:'GET', mode:'cors', redirect:'manual',
      credentials:'omit', signal:controller.signal }).then(function(response) {
      if (!read.active || read.state !== 0) return;
      read.status = response.status;
      if (!response.ok || response.type === 'opaqueredirect') { terminal(2); return; }
      var declared = response.headers.get('Content-Length');
      if (declared !== null && (!/^\d+$/.test(declared) || Number(declared) > maximum)) { terminal(3); return; }
      var reader;
      try { reader = response.body && response.body.getReader({mode:'byob'}); }
      catch (_) { terminal(6); return; }
      if (!reader) { terminal(6); return; }
      function consume(buffer) {
        if (!read.active || read.state !== 0) return;
        return reader.read(new Uint8Array(buffer, 0, limit)).then(function(part) {
          if (!read.active || read.state !== 0) return;
          if (part.done) { terminal(1); return; }
          var n = part.value.byteLength;
          if (n > limit || read.length + n > maximum) { terminal(3); return; }
          // HEAPU8 is reacquired on every callback. A WASM heap growth can replace the typed view.
          HEAPU8.set(part.value, (destination >>> 0) + read.length);
          read.length += n;
          return consume(part.value.buffer);
        });
      }
      return consume(new ArrayBuffer(limit));
    }).catch(function(_) { terminal(4); });
    return id;
  },

  GsplatBoundedFetchStateCode__deps: ['$GsplatBoundedFetchState'],
  GsplatBoundedFetchStateCode: function(id) {
    var r = GsplatBoundedFetchState.reads[id];
    return r ? r.state : 5;
  },

  GsplatBoundedFetchLength__deps: ['$GsplatBoundedFetchState'],
  GsplatBoundedFetchLength: function(id) {
    var r = GsplatBoundedFetchState.reads[id];
    return r ? r.length : 0;
  },

  GsplatBoundedFetchHttpStatus__deps: ['$GsplatBoundedFetchState'],
  GsplatBoundedFetchHttpStatus: function(id) {
    var r = GsplatBoundedFetchState.reads[id];
    return r ? r.status : 0;
  },

  GsplatBoundedFetchEnd__deps: ['$GsplatBoundedFetchState'],
  GsplatBoundedFetchEnd: function(id) {
    var r = GsplatBoundedFetchState.reads[id];
    if (!r) return;
    r.active = false; // Fetch promises may resolve after Abort; no late write to the previous payload.
    clearTimeout(r.timer);
    if (r.state === 0) r.controller.abort();
    delete GsplatBoundedFetchState.reads[id];
  }
});
