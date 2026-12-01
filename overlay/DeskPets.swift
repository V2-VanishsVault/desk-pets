// The floating desk pet: a small see-through window that sits on top of every
// app, on every Space and over full-screen apps, and follows the pointer from
// screen to screen.
//
// The plugin draws the pet (hooks/drawing.ts) and sends each change here over
// a Unix socket that only this user can open:
//
//   POST /state  {"session", "seq", "name", "line", "svg", "idleSvg", "helperSvg"?, "helpers"}
//   POST /bye    {"session"}   the session ended
//   POST /quit                 close the floating pet
//   GET  /ping                 is it running?
//   GET  /snapshot             saves what the window shows as snapshot.png beside the socket (for testing)
//
// With several sessions open, the pet shows the one that changed last. The
// pictures are SVG shown as images, so they run their CSS animation but no
// script, and reach nothing outside themselves.
//
// Built by build.sh into ~/.claude/desk-pets/Desk Pets.app; `/pet float` builds
// and opens it.
import AppKit
import Darwin
import WebKit

let socketPath = ProcessInfo.processInfo.environment["DESK_PETS_SOCKET"]
  ?? "\(NSHomeDirectory())/.claude/desk-pets/overlay.sock"
// Written "1" when the person quits the floating pet from its menu, so the
// plugin puts the pet back in its pane instead of opening it again.
let stoppedPath = ((socketPath as NSString).deletingLastPathComponent as NSString).appendingPathComponent("stopped")
let claudeAppId = "com.anthropic.claudefordesktop"

// MARK: - Messages

struct PetState: Codable {
  var session: String
  var seq: Double
  var name: String
  var line: String
  var svg: String
  var idleSvg: String
  var helperSvg: String?
  var helpers: [String]
}

struct Bye: Codable {
  var session: String
}

/// What the page draws.
struct Frame: Codable {
  var name: String
  var line: String
  var svg: String
  var helperSvg: String?
  var helpers: [String]
  var scale: Double
}

// MARK: - A tiny HTTP server on a Unix socket

final class SocketServer {
  typealias Handler = (_ method: String, _ path: String, _ body: Data) -> (Int, String)

  private static let maxHeader = 64 * 1024
  private static let maxBody = 16 * 1024 * 1024

  private let path: String
  private let handler: Handler
  private var listener: Int32 = -1
  private var source: DispatchSourceRead?
  private let queue = DispatchQueue(label: "desk-pets.server")

  init(path: String, handler: @escaping Handler) {
    self.path = path
    self.handler = handler
  }

  static func address(_ path: String) -> sockaddr_un? {
    var addr = sockaddr_un()
    addr.sun_family = sa_family_t(AF_UNIX)
    let bytes = Array(path.utf8)
    guard bytes.count < MemoryLayout.size(ofValue: addr.sun_path) else { return nil }
    withUnsafeMutableBytes(of: &addr.sun_path) { $0.copyBytes(from: bytes) }
    addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
    return addr
  }

  private static func withSockaddr<T>(_ addr: inout sockaddr_un, _ body: (UnsafePointer<sockaddr>, socklen_t) -> T) -> T {
    withUnsafePointer(to: &addr) {
      $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { body($0, socklen_t(MemoryLayout<sockaddr_un>.size)) }
    }
  }

  /// Whether another copy already answers on `path`.
  static func isAnswering(at path: String) -> Bool {
    guard var addr = address(path) else { return false }
    let fd = socket(AF_UNIX, SOCK_STREAM, 0)
    guard fd >= 0 else { return false }
    defer { close(fd) }
    return withSockaddr(&addr) { connect(fd, $0, $1) } == 0
  }

  func start() throws {
    let folder = (path as NSString).deletingLastPathComponent
    try FileManager.default.createDirectory(
      atPath: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    guard var addr = Self.address(path) else { throw ServerError("the socket path is too long: \(path)") }
    unlink(path)
    listener = socket(AF_UNIX, SOCK_STREAM, 0)
    guard listener >= 0 else { throw ServerError("can't make a socket") }
    // Only this user may connect, from the moment the socket exists.
    let mask = umask(0o077)
    let bound = Self.withSockaddr(&addr) { bind(listener, $0, $1) }
    umask(mask)
    guard bound == 0 else { throw ServerError("can't bind \(path): \(String(cString: strerror(errno)))") }
    chmod(path, 0o600)
    guard listen(listener, 16) == 0 else { throw ServerError("can't listen on \(path)") }
    let source = DispatchSource.makeReadSource(fileDescriptor: listener, queue: queue)
    source.setEventHandler { [weak self] in self?.acceptOne() }
    source.resume()
    self.source = source
  }

  func stop() {
    source?.cancel()
    if listener >= 0 { close(listener) }
    unlink(path)
  }

  private func acceptOne() {
    let fd = accept(listener, nil, nil)
    guard fd >= 0 else { return }
    var on: Int32 = 1
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
    var timeout = timeval(tv_sec: 3, tv_usec: 0)
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
    DispatchQueue.global(qos: .userInitiated).async { self.serve(fd) }
  }

  private func serve(_ fd: Int32) {
    defer { close(fd) }
    var buffer = Data()
    var chunk = [UInt8](repeating: 0, count: 64 * 1024)
    func fill() -> Bool {
      let count = read(fd, &chunk, chunk.count)
      guard count > 0 else { return false }
      buffer.append(chunk, count: count)
      return true
    }

    let blank = Data("\r\n\r\n".utf8)
    var headerEnd: Range<Data.Index>?
    while headerEnd == nil {
      headerEnd = buffer.range(of: blank)
      if headerEnd == nil, buffer.count > Self.maxHeader || !fill() { return }
    }
    guard let end = headerEnd, let head = String(data: buffer[..<end.lowerBound], encoding: .utf8) else { return }
    var lines = head.components(separatedBy: "\r\n")
    let request = lines.removeFirst().split(separator: " ")
    guard request.count >= 2 else { return reply(fd, 400, "bad request") }
    var headers: [String: String] = [:]
    for line in lines {
      guard let colon = line.firstIndex(of: ":") else { continue }
      headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
    }

    var body = Data(buffer[end.upperBound...])
    if headers["transfer-encoding"]?.lowercased().contains("chunked") == true {
      while !body.suffix(5).elementsEqual(Data("0\r\n\r\n".utf8)) {
        guard body.count <= Self.maxBody, fill() else { return reply(fd, 400, "incomplete body") }
        body = Data(buffer[end.upperBound...])
      }
      guard let decoded = Self.dechunk(body) else { return reply(fd, 400, "bad chunks") }
      body = decoded
    } else {
      let length = Int(headers["content-length"] ?? "0") ?? 0
      guard length <= Self.maxBody else { return reply(fd, 413, "too large") }
      while body.count < length {
        guard fill() else { return reply(fd, 400, "incomplete body") }
        body = Data(buffer[end.upperBound...])
      }
      body = body.prefix(length)
    }

    let (status, text) = handler(String(request[0]), String(request[1]), body)
    reply(fd, status, text)
  }

  private static func dechunk(_ data: Data) -> Data? {
    var out = Data()
    var index = data.startIndex
    let crlf = Data("\r\n".utf8)
    while true {
      guard let lineEnd = data.range(of: crlf, in: index..<data.endIndex),
            let sizeText = String(data: data[index..<lineEnd.lowerBound], encoding: .ascii),
            let size = Int(sizeText.split(separator: ";").first ?? "", radix: 16) else { return nil }
      if size == 0 { return out }
      let start = lineEnd.upperBound
      guard data.distance(from: start, to: data.endIndex) >= size + 2 else { return nil }
      let stop = data.index(start, offsetBy: size)
      out.append(data[start..<stop])
      index = data.index(stop, offsetBy: 2)
    }
  }

  private func reply(_ fd: Int32, _ status: Int, _ text: String) {
    let reasons = [200: "OK", 204: "No Content", 400: "Bad Request", 404: "Not Found", 413: "Payload Too Large", 500: "Internal Server Error"]
    let body = Array(text.utf8)
    let head = "HTTP/1.1 \(status) \(reasons[status] ?? "Error")\r\nContent-Type: text/plain; charset=utf-8\r\n"
      + "Content-Length: \(body.count)\r\nConnection: close\r\n\r\n"
    let bytes = Array(head.utf8) + body
    var sent = 0
    while sent < bytes.count {
      let count = bytes[sent...].withUnsafeBytes { write(fd, $0.baseAddress, $0.count) }
      if count <= 0 { return }
      sent += count
    }
  }
}

struct ServerError: Error, CustomStringConvertible {
  let description: String
  init(_ description: String) { self.description = description }
}

// MARK: - The page the pet is drawn in

let page = """
<!doctype html>
<html><head><meta charset="utf-8"><style>
:root{--s:1}
html,body{margin:0;height:100%;background:transparent;overflow:hidden;-webkit-user-select:none;cursor:default}
#root{position:absolute;inset:0;display:flex;flex-direction:column;justify-content:flex-end;align-items:center;gap:4px}
.helpers{display:flex;align-items:flex-end;gap:2px}
.helper{display:flex;flex-direction:column;align-items:center}
.helper img{width:calc(77px*var(--s));height:calc(93px*var(--s))}
.helper span,.more{font:600 10px -apple-system,system-ui,sans-serif;color:#fff;text-shadow:0 1px 2px #000,0 0 4px #000;max-width:calc(77px*var(--s));white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.bubble{max-width:calc(100% - 24px);box-sizing:border-box;padding:5px 11px;border-radius:12px;background:rgba(255,255,255,.96);color:#1d2230;
  font:600 12px/1.3 -apple-system,system-ui,sans-serif;text-align:center;box-shadow:0 2px 10px rgba(0,0,0,.28);
  display:-webkit-box;-webkit-line-clamp:2;margin-bottom:calc(-14px*var(--s));position:relative;z-index:1;-webkit-box-orient:vertical;overflow:hidden;transition:opacity .25s}
.bubble.empty{opacity:0}
.pet{width:calc(192px*var(--s));height:calc(232px*var(--s));filter:drop-shadow(0 3px 4px rgba(0,0,0,.35))}
.pet.boop{animation:boop .35s ease-out}
@keyframes boop{40%{transform:translateY(-12px)}}
@media (prefers-reduced-motion:reduce){.pet.boop{animation:none}}
</style></head><body><div id="root">
<div class="helpers hit" id="helpers"></div>
<div class="bubble empty hit" id="bubble"></div>
<img class="pet hit" id="pet" alt="">
</div><script>
const pet = document.getElementById('pet')
const bubble = document.getElementById('bubble')
const helpers = document.getElementById('helpers')
let shown = {svg: '', helperSvg: '', helpers: ''}
let helperUrl = ''
const toUrl = svg => URL.createObjectURL(new Blob([svg], {type: 'image/svg+xml'}))
function render(s) {
  document.documentElement.style.setProperty('--s', s.scale)
  if (s.svg !== shown.svg) {
    const old = pet.src
    pet.src = toUrl(s.svg)
    if (old) URL.revokeObjectURL(old)
    shown.svg = s.svg
  }
  pet.alt = s.line || s.name
  bubble.textContent = s.line
  bubble.classList.toggle('empty', !s.line)
  const team = JSON.stringify(s.helpers)
  const helperSvg = s.helperSvg || ''
  if (team !== shown.helpers || helperSvg !== shown.helperSvg) {
    if (helperSvg !== shown.helperSvg) {
      if (helperUrl) URL.revokeObjectURL(helperUrl)
      helperUrl = helperSvg ? toUrl(helperSvg) : ''
    }
    helpers.replaceChildren()
    if (helperUrl) {
      for (const task of s.helpers.slice(0, 4)) {
        const box = document.createElement('div')
        box.className = 'helper'
        const img = document.createElement('img')
        img.src = helperUrl
        img.alt = task
        const label = document.createElement('span')
        label.textContent = task
        box.append(img, label)
        helpers.append(box)
      }
      if (s.helpers.length > 4) {
        const more = document.createElement('span')
        more.className = 'more'
        more.textContent = '+' + (s.helpers.length - 4)
        helpers.append(more)
      }
    }
    shown.helpers = team
    shown.helperSvg = helperSvg
  }
  requestAnimationFrame(report)
}
function boop() {
  pet.classList.remove('boop')
  void pet.offsetWidth
  pet.classList.add('boop')
}
// Where the pet can be grabbed: everywhere else, clicks go to the app beneath.
function report() {
  const rects = [...document.querySelectorAll('.hit')]
    .filter(el => !el.classList.contains('empty') && el.childNodes.length + (el.tagName === 'IMG' ? 1 : 0) > 0)
    .map(el => el.getBoundingClientRect())
    .filter(r => r.width > 0 && r.height > 0)
    .map(r => [r.x, r.y, r.width, r.height])
  window.webkit.messageHandlers.hits.postMessage(rects)
}
pet.addEventListener('load', report)
window.addEventListener('resize', report)
</script></body></html>
"""

// MARK: - The window

final class PetPanel: NSPanel {
  override var canBecomeKey: Bool { false }
  override var canBecomeMain: Bool { false }
}

/// Sits over the page and takes the mouse where the pet is: drag, click, right-click.
final class GrabView: NSView {
  weak var controller: PetController?
  override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
  override func mouseDown(with event: NSEvent) { controller?.grab() }
  override func mouseDragged(with event: NSEvent) { controller?.drag() }
  override func mouseUp(with event: NSEvent) { controller?.release() }
  override func rightMouseDown(with event: NSEvent) { controller?.showMenu(event, in: self) }
}

final class PetController: NSObject, NSApplicationDelegate, WKScriptMessageHandler, WKNavigationDelegate {
  private static let baseWidth = 320.0
  private static let bubbleRoom = 64.0
  private static let petHeight = 232.0
  private static let helperRoom = 112.0
  private static let followDelay = 0.8
  private static let sizes: [(String, Double)] = [("Small", 0.6), ("Medium", 0.8), ("Large", 1.0)]

  private var server: SocketServer?
  private var window: PetPanel!
  private var webView: WKWebView!
  private var grabView: GrabView!
  private var isPageReady = false
  private var pendingFrame: Frame?

  /// The latest state of each session, and when it came.
  private var sessions: [String: (state: PetState, at: Date)] = [:]
  private var lastShown: PetState?
  private var hitRects: [NSRect] = []

  private var screenId: String?
  private var candidate: (id: String, since: Date)?
  private var dragStart: (mouse: NSPoint, origin: NSPoint)?
  private var hasMoved = false
  private var ticker: Timer?

  private let defaults = UserDefaults.standard
  private var scale: Double {
    get { defaults.object(forKey: "scale") as? Double ?? 0.8 }
    set { defaults.set(newValue, forKey: "scale") }
  }
  private var follows: Bool {
    get { defaults.object(forKey: "follows") as? Bool ?? true }
    set { defaults.set(newValue, forKey: "follows") }
  }
  /// Where the pet sits on each screen: its distance from the right and bottom of the screen's usable area.
  private var spots: [String: [Double]] {
    get { defaults.dictionary(forKey: "spots") as? [String: [Double]] ?? [:] }
    set { defaults.set(newValue, forKey: "spots") }
  }

  func applicationDidFinishLaunching(_ notification: Notification) {
    makeWindow()
    let server = SocketServer(path: socketPath) { [weak self] method, path, body in
      self?.handle(method, path, body) ?? (404, "")
    }
    do {
      try server.start()
    } catch {
      FileHandle.standardError.write(Data("desk-pets overlay: \(error)\n".utf8))
      exit(1)
    }
    self.server = server
    try? "".write(toFile: stoppedPath, atomically: true, encoding: .utf8)

    for signal in [SIGTERM, SIGINT, SIGHUP] {
      Darwin.signal(signal, SIG_IGN)
      let source = DispatchSource.makeSignalSource(signal: signal, queue: .main)
      source.setEventHandler { NSApp.terminate(nil) }
      source.resume()
      signalSources.append(source)
    }

    NotificationCenter.default.addObserver(
      self, selector: #selector(screensChanged), name: NSApplication.didChangeScreenParametersNotification, object: nil)
    let ticker = Timer(timeInterval: 0.1, repeats: true) { [weak self] _ in self?.tick() }
    RunLoop.main.add(ticker, forMode: .common)
    self.ticker = ticker
  }

  private var signalSources: [DispatchSourceSignal] = []

  func applicationWillTerminate(_ notification: Notification) {
    server?.stop()
  }

  // MARK: Requests (on the server's thread)

  private func handle(_ method: String, _ path: String, _ body: Data) -> (Int, String) {
    switch (method, path) {
    case ("GET", "/ping"):
      return (200, "ok")
    case ("POST", "/state"):
      guard let state = try? JSONDecoder().decode(PetState.self, from: body) else { return (400, "bad state") }
      DispatchQueue.main.async { self.receive(state) }
      return (204, "")
    case ("POST", "/bye"):
      guard let bye = try? JSONDecoder().decode(Bye.self, from: body) else { return (400, "bad bye") }
      DispatchQueue.main.async { self.forget(bye.session) }
      return (204, "")
    case ("GET", "/snapshot"):
      let done = DispatchSemaphore(value: 0)
      var answer = (500, "no snapshot")
      DispatchQueue.main.async {
        self.webView.takeSnapshot(with: nil) { image, _ in
          let path = ((socketPath as NSString).deletingLastPathComponent as NSString).appendingPathComponent("snapshot.png")
          if let tiff = image?.tiffRepresentation, let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]),
             (try? png.write(to: URL(fileURLWithPath: path))) != nil {
            answer = (200, "\(path)\n\(self.window.frame)\nvisible=\(self.window.isVisible)")
          }
          done.signal()
        }
      }
      _ = done.wait(timeout: .now() + 3)
      return answer
    case ("POST", "/quit"):
      DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { NSApp.terminate(nil) }
      return (204, "")
    default:
      return (404, "not found")
    }
  }

  private func receive(_ state: PetState) {
    // Sends can overtake each other; a stale one changes nothing.
    if let known = sessions[state.session], known.state.seq >= state.seq { return }
    sessions[state.session] = (state, Date())
    show()
  }

  private func forget(_ session: String) {
    sessions[session] = nil
    show()
  }

  /// Draws the session that changed last, or the last pet shown, resting, once none is left.
  private func show() {
    let frame: Frame
    if let latest = sessions.values.max(by: { $0.at < $1.at })?.state {
      lastShown = latest
      frame = Frame(name: latest.name, line: latest.line, svg: latest.svg,
                    helperSvg: latest.helperSvg, helpers: latest.helpers, scale: scale)
    } else if let last = lastShown {
      frame = Frame(name: last.name, line: "", svg: last.idleSvg, helperSvg: nil, helpers: [], scale: scale)
    } else {
      return
    }
    draw(frame)
    if !window.isVisible {
      place(on: screenUnderPointer() ?? NSScreen.main)
      window.orderFrontRegardless()
    }
  }

  private func draw(_ frame: Frame) {
    guard isPageReady else {
      pendingFrame = frame
      return
    }
    guard let data = try? JSONEncoder().encode(frame), let json = String(data: data, encoding: .utf8) else { return }
    webView.evaluateJavaScript("render(\(json))")
  }

  private func redraw() {
    if let last = lastShown, sessions.isEmpty {
      draw(Frame(name: last.name, line: "", svg: last.idleSvg, helperSvg: nil, helpers: [], scale: scale))
    } else {
      show()
    }
  }

  // MARK: Window

  private var size: NSSize {
    NSSize(width: (Self.baseWidth * scale).rounded(.up),
           height: (Self.bubbleRoom + (Self.petHeight + Self.helperRoom) * scale).rounded(.up))
  }

  private func makeWindow() {
    let window = PetPanel(
      contentRect: NSRect(origin: .zero, size: size),
      styleMask: [.borderless, .nonactivatingPanel],
      backing: .buffered, defer: false)
    window.isOpaque = false
    window.backgroundColor = .clear
    window.hasShadow = false
    window.level = .statusBar
    window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
    window.hidesOnDeactivate = false
    window.isReleasedWhenClosed = false
    window.ignoresMouseEvents = true
    window.animationBehavior = .none

    let config = WKWebViewConfiguration()
    config.userContentController.add(self, name: "hits")
    let webView = WKWebView(frame: NSRect(origin: .zero, size: size), configuration: config)
    webView.setValue(false, forKey: "drawsBackground")
    webView.underPageBackgroundColor = .clear
    webView.navigationDelegate = self
    webView.autoresizingMask = [.width, .height]

    let content = NSView(frame: NSRect(origin: .zero, size: size))
    content.wantsLayer = true
    content.layer?.backgroundColor = NSColor.clear.cgColor
    content.addSubview(webView)
    let grabView = GrabView(frame: content.bounds)
    grabView.autoresizingMask = [.width, .height]
    grabView.controller = self
    content.addSubview(grabView)
    window.contentView = content

    self.window = window
    self.webView = webView
    self.grabView = grabView
    webView.loadHTMLString(page, baseURL: nil)
  }

  func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
    isPageReady = true
    if let frame = pendingFrame {
      pendingFrame = nil
      draw(frame)
    }
  }

  func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
    guard let rects = message.body as? [[Double]] else { return }
    hitRects = rects.compactMap { $0.count == 4 ? NSRect(x: $0[0], y: $0[1], width: $0[2], height: $0[3]) : nil }
  }

  private static func id(of screen: NSScreen) -> String {
    (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.stringValue ?? screen.localizedName
  }

  private func screenUnderPointer() -> NSScreen? {
    let mouse = NSEvent.mouseLocation
    return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
  }

  /// Puts the pet in its spot on `screen`: where it was last left there, else the bottom right.
  private func place(on screen: NSScreen?) {
    guard let screen else { return }
    let area = screen.visibleFrame
    let size = self.size
    let spot = spots[Self.id(of: screen)] ?? [16, 0]
    let x = min(max(area.maxX - spot[0] - size.width, area.minX), area.maxX - size.width)
    let y = min(max(area.minY + spot[1], area.minY), area.maxY - size.height)
    window.setFrame(NSRect(x: x, y: y, width: size.width, height: size.height), display: true)
    screenId = Self.id(of: screen)
  }

  /// Fades out and back in on the screen the pointer moved to.
  private func hop(to screen: NSScreen) {
    screenId = Self.id(of: screen)
    NSAnimationContext.runAnimationGroup({ context in
      context.duration = 0.15
      window.animator().alphaValue = 0
    }, completionHandler: { [weak self] in
      guard let self else { return }
      self.place(on: screen)
      NSAnimationContext.runAnimationGroup { context in
        context.duration = 0.2
        self.window.animator().alphaValue = 1
      }
    })
  }

  @objc private func screensChanged() {
    let current = NSScreen.screens.first { Self.id(of: $0) == screenId }
    place(on: current ?? screenUnderPointer() ?? NSScreen.main)
  }

  private func tick() {
    guard window.isVisible else { return }
    let mouse = NSEvent.mouseLocation

    // Take the mouse only over the pet, its bubble and its helpers.
    let inWindow = window.convertPoint(fromScreen: mouse)
    let onPage = NSPoint(x: inWindow.x, y: window.frame.height - inWindow.y)
    let isOver = dragStart != nil || hitRects.contains { $0.contains(onPage) }
    if window.ignoresMouseEvents == isOver {
      window.ignoresMouseEvents = !isOver
    }

    // Follow the pointer to another screen once it has stayed there a moment.
    guard follows, dragStart == nil, let screen = screenUnderPointer() else {
      candidate = nil
      return
    }
    let id = Self.id(of: screen)
    if id == screenId {
      candidate = nil
    } else if let candidate, candidate.id == id {
      if Date().timeIntervalSince(candidate.since) >= Self.followDelay {
        self.candidate = nil
        hop(to: screen)
      }
    } else {
      candidate = (id, Date())
    }
  }

  // MARK: Mouse

  func grab() {
    dragStart = (NSEvent.mouseLocation, window.frame.origin)
    hasMoved = false
  }

  func drag() {
    guard let start = dragStart else { return }
    let mouse = NSEvent.mouseLocation
    let dx = mouse.x - start.mouse.x
    let dy = mouse.y - start.mouse.y
    if hypot(dx, dy) > 3 { hasMoved = true }
    if hasMoved {
      window.setFrameOrigin(NSPoint(x: start.origin.x + dx, y: start.origin.y + dy))
    }
  }

  func release() {
    defer { dragStart = nil }
    guard hasMoved else {
      // A click: a little hop, and Claude comes to the front.
      webView.evaluateJavaScript("boop()")
      NSRunningApplication.runningApplications(withBundleIdentifier: claudeAppId).first?.activate()
      return
    }
    let center = NSPoint(x: window.frame.midX, y: window.frame.midY)
    guard let screen = NSScreen.screens.first(where: { NSMouseInRect(center, $0.frame, false) }) ?? window.screen else { return }
    let area = screen.visibleFrame
    var spots = self.spots
    spots[Self.id(of: screen)] = [max(area.maxX - window.frame.maxX, 0), max(window.frame.minY - area.minY, 0)]
    self.spots = spots
    place(on: screen)
  }

  func showMenu(_ event: NSEvent, in view: NSView) {
    let menu = NSMenu()
    let title = NSMenuItem(title: lastShown?.name ?? "Desk pet", action: nil, keyEquivalent: "")
    title.isEnabled = false
    menu.addItem(title)
    menu.addItem(.separator())

    let follow = NSMenuItem(title: "Follow the Pointer Between Screens", action: #selector(toggleFollow), keyEquivalent: "")
    follow.target = self
    follow.state = follows ? .on : .off
    menu.addItem(follow)

    let sizeItem = NSMenuItem(title: "Size", action: nil, keyEquivalent: "")
    let sizeMenu = NSMenu()
    for (name, value) in Self.sizes {
      let item = NSMenuItem(title: name, action: #selector(pickSize(_:)), keyEquivalent: "")
      item.target = self
      item.representedObject = value
      item.state = abs(scale - value) < 0.01 ? .on : .off
      sizeMenu.addItem(item)
    }
    sizeItem.submenu = sizeMenu
    menu.addItem(sizeItem)

    let reset = NSMenuItem(title: "Back to the Corner", action: #selector(resetSpot), keyEquivalent: "")
    reset.target = self
    menu.addItem(reset)
    menu.addItem(.separator())

    let quit = NSMenuItem(title: "Put the Pet Back in Claude", action: #selector(quit), keyEquivalent: "")
    quit.target = self
    menu.addItem(quit)
    NSMenu.popUpContextMenu(menu, with: event, for: view)
  }

  @objc private func toggleFollow() { follows.toggle() }

  @objc private func pickSize(_ item: NSMenuItem) {
    guard let value = item.representedObject as? Double else { return }
    scale = value
    let screen = NSScreen.screens.first { Self.id(of: $0) == screenId }
    place(on: screen ?? NSScreen.main)
    redraw()
  }

  @objc private func resetSpot() {
    guard let id = screenId else { return }
    var spots = self.spots
    spots[id] = nil
    self.spots = spots
    place(on: NSScreen.screens.first { Self.id(of: $0) == id })
  }

  @objc private func quit() {
    try? "1".write(toFile: stoppedPath, atomically: true, encoding: .utf8)
    NSApp.terminate(nil)
  }
}

// MARK: - Start

if SocketServer.isAnswering(at: socketPath) {
  // Already floating.
  exit(0)
}
let app = NSApplication.shared
let controller = PetController()
app.delegate = controller
app.setActivationPolicy(.accessory)
app.run()
