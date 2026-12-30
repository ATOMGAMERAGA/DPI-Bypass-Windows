use crate::canvas::{mix, Canvas, Colour};
use crate::sha256::Sha256;
use crate::{Options, Stage, DAMAGED, FAILED, REFUSED};
use std::ffi::{c_void, OsStr};
use std::fs::{File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use std::process::{Command, Stdio};
use std::ptr::{null, null_mut};
use std::time::Duration;

type Handle = *mut c_void;

/// Setup finds the window by this name; installer/DpiBypass.iss has it too.
const CLASS: &str = "DpiBypassUpdater";
/// From Setup: how many thousandths of the files are in place.
const PROGRESS: u32 = 0x8001;
/// From the worker: which stage comes next.
const STAGE: u32 = 0x8002;
/// From the worker: the end, and what to exit with.
const DONE: u32 = 0x8003;

const WIDTH: f32 = 640.0;
const HEIGHT: f32 = 320.0;
/// The dark side with the shield, as wide as it is in the app's own question.
const STAGE_WIDTH: f32 = 224.0;
const ICON: f32 = 124.0;
const EDGE: f32 = 32.0;
const FRAME: u32 = 15;

const SHARE_READ: u32 = 1;
const CANCELLED: u32 = 1223;
const NO_CLOSE_PROCESS: u32 = 0x40;
const NO_ASYNC: u32 = 0x100;
const INFINITE: u32 = u32::MAX;

#[repr(C)]
struct ShellExecuteInfo {
    size: u32,
    mask: u32,
    window: Handle,
    verb: *const u16,
    file: *const u16,
    parameters: *const u16,
    directory: *const u16,
    show: i32,
    instance: Handle,
    id_list: Handle,
    class: *const u16,
    key: Handle,
    hot_key: u32,
    monitor: Handle,
    process: Handle,
}

#[repr(C)]
struct WindowClass {
    size: u32,
    style: u32,
    procedure: extern "system" fn(Handle, u32, usize, isize) -> isize,
    class_extra: i32,
    window_extra: i32,
    instance: Handle,
    icon: Handle,
    cursor: Handle,
    background: Handle,
    menu: *const u16,
    name: *const u16,
    small_icon: Handle,
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Rect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

#[repr(C)]
struct Message {
    window: Handle,
    message: u32,
    first: usize,
    second: isize,
    time: u32,
    x: i32,
    y: i32,
    private: u32,
}

#[repr(C)]
struct Paint {
    dc: Handle,
    erase: i32,
    area: Rect,
    restore: i32,
    update: i32,
    reserved: [u8; 32],
}

#[repr(C)]
#[derive(Default)]
struct BitmapHeader {
    size: u32,
    width: i32,
    height: i32,
    planes: u16,
    bits: u16,
    compression: u32,
    rest: [u32; 6],
}

#[link(name = "kernel32")]
extern "system" {
    fn WaitForSingleObject(handle: Handle, milliseconds: u32) -> u32;
    fn GetExitCodeProcess(process: Handle, code: *mut u32) -> i32;
    fn GetModuleHandleW(name: *const u16) -> Handle;
}

#[link(name = "shell32")]
extern "system" {
    fn ShellExecuteExW(info: *mut ShellExecuteInfo) -> i32;
}

#[link(name = "ole32")]
extern "system" {
    fn CoInitializeEx(reserved: *const c_void, model: u32) -> i32;
}

#[link(name = "dwmapi")]
extern "system" {
    fn DwmSetWindowAttribute(window: Handle, attribute: u32, value: *const c_void, size: u32) -> i32;
}

#[link(name = "user32")]
extern "system" {
    fn SetProcessDpiAwarenessContext(context: isize) -> i32;
    fn GetDpiForSystem() -> u32;
    fn GetDpiForWindow(window: Handle) -> u32;
    fn RegisterClassExW(class: *const WindowClass) -> u16;
    #[allow(clippy::too_many_arguments)]
    fn CreateWindowExW(
        extended: u32, class: *const u16, title: *const u16, style: u32, x: i32, y: i32, width: i32, height: i32,
        parent: Handle, menu: Handle, instance: Handle, data: *const c_void,
    ) -> Handle;
    fn DefWindowProcW(window: Handle, message: u32, first: usize, second: isize) -> isize;
    fn SetWindowLongPtrW(window: Handle, index: i32, value: isize) -> isize;
    fn GetWindowLongPtrW(window: Handle, index: i32) -> isize;
    fn ShowWindow(window: Handle, command: i32) -> i32;
    fn SetForegroundWindow(window: Handle) -> i32;
    fn SetWindowTextW(window: Handle, text: *const u16) -> i32;
    fn SetWindowPos(window: Handle, after: Handle, x: i32, y: i32, width: i32, height: i32, flags: u32) -> i32;
    fn SystemParametersInfoW(action: u32, first: u32, second: *mut c_void, flags: u32) -> i32;
    fn GetMessageW(message: *mut Message, window: Handle, first: u32, last: u32) -> i32;
    fn TranslateMessage(message: *const Message) -> i32;
    fn DispatchMessageW(message: *const Message) -> isize;
    fn PostMessageW(window: Handle, message: u32, first: usize, second: isize) -> i32;
    fn PostQuitMessage(code: i32);
    fn DestroyWindow(window: Handle) -> i32;
    fn SetTimer(window: Handle, id: usize, milliseconds: u32, procedure: *const c_void) -> usize;
    fn InvalidateRect(window: Handle, area: *const Rect, erase: i32) -> i32;
    fn BeginPaint(window: Handle, paint: *mut Paint) -> Handle;
    fn EndPaint(window: Handle, paint: *const Paint) -> i32;
    fn GetClientRect(window: Handle, area: *mut Rect) -> i32;
    fn DrawTextW(dc: Handle, text: *const u16, length: i32, area: *mut Rect, format: u32) -> i32;
    fn DrawIconEx(dc: Handle, x: i32, y: i32, icon: Handle, width: i32, height: i32, step: u32, brush: Handle, flags: u32) -> i32;
    fn PrivateExtractIconsW(file: *const u16, index: i32, width: i32, height: i32, icons: *mut Handle, ids: *mut u32, count: u32, flags: u32) -> u32;
    fn LoadCursorW(instance: Handle, name: usize) -> Handle;
    fn WaitForInputIdle(process: Handle, milliseconds: u32) -> u32;
}

#[link(name = "gdi32")]
extern "system" {
    fn CreateCompatibleDC(dc: Handle) -> Handle;
    fn DeleteDC(dc: Handle) -> i32;
    fn CreateDIBSection(dc: Handle, info: *const BitmapHeader, usage: u32, bits: *mut *mut u32, section: Handle, offset: u32) -> Handle;
    fn SelectObject(dc: Handle, object: Handle) -> Handle;
    fn DeleteObject(object: Handle) -> i32;
    fn BitBlt(to: Handle, x: i32, y: i32, width: i32, height: i32, from: Handle, from_x: i32, from_y: i32, operation: u32) -> i32;
    fn SetTextColor(dc: Handle, colour: u32) -> u32;
    fn SetBkMode(dc: Handle, mode: i32) -> i32;
    fn GdiFlush() -> i32;
    #[allow(clippy::too_many_arguments)]
    fn CreateFontW(
        height: i32, width: i32, escapement: i32, orientation: i32, weight: i32, italic: u32, underline: u32, strike: u32,
        charset: u32, precision: u32, clip: u32, quality: u32, family: u32, name: *const u16,
    ) -> Handle;
    fn AddFontMemResourceEx(font: *const u8, size: u32, reserved: *mut c_void, count: *mut u32) -> Handle;
}

/// The app's own font. In here as well, because the app's files are what is being replaced.
const FONTS: [&[u8]; 2] = [
    include_bytes!("../../../src/DpiBypass.App/Assets/Fonts/Inter-Regular.ttf"),
    include_bytes!("../../../src/DpiBypass.App/Assets/Fonts/Inter-SemiBold.ttf"),
];

/// The app's own colours; src/DpiBypass.App/Theme has the same values.
struct Palette {
    back: Colour,
    border: Colour,
    title: Colour,
    text: Colour,
    track: Colour,
    done: Colour,
    failed: Colour,
}

const DARK: Palette = Palette {
    back: 0x18243A, border: 0x344765, title: 0xF2F5FA, text: 0x9FAAC0, track: 0x303A50, done: 0x4ED88A, failed: 0xFF7C70,
};
const LIGHT: Palette = Palette {
    back: 0xFFFFFF, border: 0xD8DFEB, title: 0x111C2E, text: 0x5A6273, track: 0xE1E3E9, done: 0x0F7A41, failed: 0xC0392E,
};

/// AppStage* and AppBrandBrush, which are the same in both palettes.
const STAGE_TOP: Colour = 0x0D1526;
const STAGE_BOTTOM: Colour = 0x162544;
const STAGE_TEXT: Colour = 0xF2F5FA;
const GLOW: [Colour; 2] = [0x2B8FC4, 0x2F62C8];
const BRAND: [Colour; 2] = [0x25CBEF, 0x398AF5];
const STREAK: Colour = 0x4E9BFF;
/// Left, top, width and strength; the width of the stage is where they start over.
const STREAKS: [[f32; 4]; 5] =
    [[8.0, 74.0, 46.0, 0.3], [152.0, 104.0, 60.0, 0.6], [16.0, 138.0, 40.0, 0.6], [176.0, 164.0, 34.0, 0.3], [34.0, 192.0, 54.0, 0.4]];

struct Window {
    stage: Stage,
    /// Where the bar is drawn, on its way to where it should be.
    shown: f32,
    /// How far the "no idea how long" bar has travelled, in trips.
    travel: f32,
    /// Where the streaks behind the shield are, in widths of the stage.
    flow: f32,
    /// What never changes, drawn once for each size: the light behind the shield is not cheap.
    backdrop: Vec<u32>,
    still: bool,
    outlined: bool,
    palette: &'static Palette,
    version: String,
    icon: Handle,
}

pub fn run(options: Options) -> i32 {
    unsafe {
        SetProcessDpiAwarenessContext(-4);
        for font in FONTS {
            // Without it Windows picks a font of its own, and the window is still readable.
            AddFontMemResourceEx(font.as_ptr(), font.len() as u32, null_mut(), &mut 0);
        }

        let class = wide(CLASS);
        let instance = GetModuleHandleW(null());
        let scale = GetDpiForSystem().max(96) as f32 / 96.0;
        let icon = icon_of(&options.app, (ICON * scale) as i32);

        RegisterClassExW(&WindowClass {
            size: size_of::<WindowClass>() as u32,
            style: 0x0002_0000, // a shadow, where the system does not draw one by itself
            procedure,
            class_extra: 0,
            window_extra: 0,
            instance,
            icon,
            cursor: LoadCursorW(null_mut(), 32512),
            background: null_mut(),
            menu: null(),
            name: class.as_ptr(),
            small_icon: icon,
        });

        let mut desk = Rect::default();
        SystemParametersInfoW(0x30, 0, (&raw mut desk).cast(), 0);
        let (width, height) = ((WIDTH * scale) as i32, (HEIGHT * scale) as i32);
        let title = wide("DPI Bypass güncelleniyor");
        let window = CreateWindowExW(
            0x0004_0000, class.as_ptr(), title.as_ptr(), 0x8000_0000,
            desk.left + (desk.right - desk.left - width) / 2, desk.top + (desk.bottom - desk.top - height) / 2, width, height,
            null_mut(), null_mut(), instance, null(),
        );
        if window.is_null() {
            return FAILED;
        }

        let mut animated = 1i32;
        SystemParametersInfoW(0x1042, 0, (&raw mut animated).cast(), 0);
        let round = 2u32;
        let rounded = DwmSetWindowAttribute(window, 33, (&raw const round).cast(), 4) == 0;
        let palette = if options.light { &LIGHT } else { &DARK };
        let border = reversed(palette.border);
        DwmSetWindowAttribute(window, 34, (&raw const border).cast(), 4);

        let state = Box::into_raw(Box::new(Window {
            stage: Stage::Asking,
            shown: 0.0,
            travel: 0.0,
            flow: 0.0,
            backdrop: Vec::new(),
            still: options.still || animated == 0,
            outlined: !rounded,
            palette,
            version: options.version.clone(),
            icon,
        }));
        SetWindowLongPtrW(window, -21, state as isize);
        SetTimer(window, 1, FRAME, null());
        ShowWindow(window, 5);
        SetForegroundWindow(window);

        let address = window as usize;
        std::thread::spawn(move || {
            let code = install(address as Handle, &options);
            PostMessageW(address as Handle, DONE, code as usize, 0);
        });

        let mut message = std::mem::zeroed::<Message>();
        while GetMessageW(&mut message, null_mut(), 0, 0) > 0 {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
        drop(Box::from_raw(state));
        message.first as i32
    }
}

/// Everything that takes time, off the thread that draws.
unsafe fn install(window: Handle, options: &Options) -> i32 {
    let show = |stage: usize| PostMessageW(window, STAGE, stage, 0);

    // Held open for as long as Setup runs: nobody can change the file between the moment
    // it is checked and the moment Windows gives it administrator rights.
    let Some(_held) = checked(&options.setup, &options.sha256) else { return DAMAGED };

    CoInitializeEx(null(), 2 | 4);
    let (verb, file) = (wide("runas"), wide(&options.setup));
    let parameters = wide("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /UPDATE=1 /MERGETASKS=\"!desktopicon\"");
    let mut order: ShellExecuteInfo = std::mem::zeroed();
    order.size = size_of::<ShellExecuteInfo>() as u32;
    order.mask = NO_CLOSE_PROCESS | NO_ASYNC;
    order.window = window;
    order.verb = verb.as_ptr();
    order.file = file.as_ptr();
    order.parameters = parameters.as_ptr();
    order.show = 1;
    if ShellExecuteExW(&mut order) == 0 {
        let refused = std::io::Error::last_os_error().raw_os_error() == Some(CANCELLED as i32);
        return if refused { REFUSED } else { FAILED };
    }

    show(1);
    let mut out = std::io::stdout();
    let _ = out.write_all(b"started\n").and_then(|()| out.flush());

    let mut code = u32::MAX;
    WaitForSingleObject(order.process, INFINITE);
    GetExitCodeProcess(order.process, &mut code);

    show(if code == 0 { 2 } else { 3 });
    let open = open_app(options);
    if code != 0 {
        std::thread::sleep(Duration::from_secs(7));
        return FAILED;
    }
    std::thread::sleep(Duration::from_millis(600));
    if open { 0 } else { FAILED }
}

fn checked(path: &str, expected: &str) -> Option<File> {
    let mut file = OpenOptions::new().read(true).share_mode(SHARE_READ).open(path).ok()?;
    let mut hash = Sha256::new();
    let mut buffer = vec![0; 1 << 20];
    loop {
        match file.read(&mut buffer).ok()? {
            0 => break,
            read => hash.update(&buffer[..read]),
        }
    }
    (hash.finish() == expected).then_some(file)
}

/// Starts the program as the user this one runs as, and stays until its window can come up.
unsafe fn open_app(options: &Options) -> bool {
    let app = Path::new(&options.app);
    let mut command = Command::new(app);
    // Its output is not for the app that started this one, which is gone by now.
    command.arg("--show").stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    if options.resume {
        command.arg("--resume");
    }
    if let Some(folder) = app.parent() {
        command.current_dir(folder);
    }
    match command.spawn() {
        Ok(child) => {
            WaitForInputIdle(child.as_raw_handle().cast(), 20_000);
            true
        }
        Err(_) => false,
    }
}

extern "system" fn procedure(window: Handle, message: u32, first: usize, second: isize) -> isize {
    unsafe {
        let state = GetWindowLongPtrW(window, -21) as *mut Window;
        let Some(state) = state.as_mut() else { return DefWindowProcW(window, message, first, second) };
        match message {
            PROGRESS if matches!(state.stage, Stage::Closing | Stage::Copying(_)) => {
                state.stage = Stage::Copying(first.min(1000) as u32);
                InvalidateRect(window, null(), 0);
            }
            STAGE => {
                state.stage = match first {
                    1 => Stage::Closing,
                    2 => Stage::Opening,
                    _ => Stage::Failed,
                };
                // What a screen reader says when the window changes.
                SetWindowTextW(window, wide(format!("DPI Bypass · {}", state.stage.title())).as_ptr());
                InvalidateRect(window, null(), 0);
            }
            DONE => {
                SetWindowLongPtrW(window, -21, 0);
                DestroyWindow(window);
                PostQuitMessage(first as i32);
            }
            // The timer.
            0x0113 => {
                if advance(state) {
                    InvalidateRect(window, null(), 0);
                }
            }
            // Painting, and no separate erasing before it.
            0x000F => paint(window, state),
            0x0014 => return 1,
            // Nothing to press, so all of it is a handle to move it by.
            0x0084 => return 2,
            // Closing it would not stop Setup, only hide that it is running.
            0x0010 => {}
            // Moved to a screen with another scale.
            0x02E0 => {
                let area = &*(second as *const Rect);
                SetWindowPos(window, null_mut(), area.left, area.top, area.right - area.left, area.bottom - area.top, 0x14);
                InvalidateRect(window, null(), 0);
            }
            _ => return DefWindowProcW(window, message, first, second),
        }
        0
    }
}

/// One frame further; false when nothing on screen changed.
fn advance(state: &mut Window) -> bool {
    let busy = !state.still && !matches!(state.stage, Stage::Opening | Stage::Failed);
    if busy {
        state.flow = (state.flow + FRAME as f32 / 2400.0) % 1.0;
    }
    match state.stage.progress() {
        Some(target) => {
            let left = target - state.shown;
            if left.abs() < 0.0005 {
                return busy;
            }
            state.shown = if state.still || left.abs() < 0.002 { target } else { state.shown + left * 0.14 };
            true
        }
        None => {
            if busy {
                state.travel = (state.travel + FRAME as f32 / 1500.0) % 1.0;
            }
            busy
        }
    }
}

unsafe fn paint(window: Handle, state: &mut Window) {
    let mut paint = std::mem::zeroed::<Paint>();
    let screen = BeginPaint(window, &mut paint);
    let mut area = Rect::default();
    GetClientRect(window, &mut area);
    let (width, height) = (area.right, area.bottom);
    let scale = GetDpiForWindow(window).max(96) as f32 / 96.0;

    let header = BitmapHeader { size: 40, width, height: -height, planes: 1, bits: 32, ..Default::default() };
    let mut bits = null_mut();
    let dc = CreateCompatibleDC(screen);
    let bitmap = CreateDIBSection(dc, &header, 0, &mut bits, null_mut(), 0);
    if !bitmap.is_null() && width > 0 && height > 0 {
        let previous = SelectObject(dc, bitmap);
        let pixels = std::slice::from_raw_parts_mut(bits, (width * height) as usize);
        if state.backdrop.len() != pixels.len() {
            state.backdrop = vec![0; pixels.len()];
            let mut canvas = Canvas { pixels: &mut state.backdrop, width: width as usize };
            draw_backdrop(&mut canvas, state.palette, state.outlined, scale, height as f32);
        }
        pixels.copy_from_slice(&state.backdrop);
        draw_bars(&mut Canvas { pixels, width: width as usize }, state, scale);
        draw_content(dc, state, scale);
        GdiFlush();
        BitBlt(screen, 0, 0, width, height, dc, 0, 0, 0x00CC_0020);
        SelectObject(dc, previous);
    }
    DeleteObject(bitmap);
    DeleteDC(dc);
    EndPaint(window, &paint);
}

fn draw_backdrop(canvas: &mut Canvas, palette: &Palette, outlined: bool, scale: f32, height: f32) {
    let width = canvas.width as f32;
    canvas.bar(0.0, 0.0, width, height, 0.0, palette.back);

    let stage = STAGE_WIDTH * scale;
    for y in 0..height as usize {
        let down = y as f32 / height;
        for x in 0..(stage as usize).min(canvas.width) {
            let across = x as f32 / stage;
            let base = mix(STAGE_TOP, STAGE_BOTTOM, across * 0.25 + down * 0.75);
            // Brightest behind the shield, and gone before it reaches the top and the bottom.
            let away = ((across - 0.5) / 0.95).hypot((down - 0.4) / 0.56).min(1.0);
            let light = 1.0 - away;
            canvas.pixels[y * canvas.width + x] = mix(base, mix(GLOW[1], GLOW[0], light * light), light * 0.55);
        }
    }

    if outlined {
        let line = scale.max(1.0).floor();
        canvas.bar(0.0, 0.0, width, line, 0.0, palette.border);
        canvas.bar(0.0, height - line, width, line, 0.0, palette.border);
        canvas.bar(0.0, 0.0, line, height, 0.0, palette.border);
        canvas.bar(width - line, 0.0, line, height, 0.0, palette.border);
    }
}

fn draw_bars(canvas: &mut Canvas, state: &Window, scale: f32) {
    let palette = state.palette;
    for [left, top, length, strength] in STREAKS {
        let left = (left + state.flow * STAGE_WIDTH) % STAGE_WIDTH;
        // Out at the edge of the stage rather than over the words.
        let shown = length.min(STAGE_WIDTH - left);
        canvas.shape(left * scale, top * scale, shown * scale, 4.0 * scale, 2.0 * scale, |at| (STREAK, at * shown / length * strength));
        if shown < length {
            let rest = length - shown;
            canvas.shape(0.0, top * scale, rest * scale, 4.0 * scale, 2.0 * scale, |at| (STREAK, (shown + at * rest) / length * strength));
        }
    }

    let (left, top, thick) = ((STAGE_WIDTH + EDGE) * scale, 236.0 * scale, 8.0 * scale);
    let full = canvas.width as f32 - left - EDGE * scale;
    let mut bar = |from: f32, to: f32, colours: [Colour; 2]| {
        canvas.shape(left + full * from, top, full * (to - from), thick, thick / 2.0, |at| (mix(colours[0], colours[1], at), 1.0));
    };
    bar(0.0, 1.0, if state.stage == Stage::Failed { [palette.failed; 2] } else { [palette.track; 2] });
    match state.stage {
        Stage::Failed => {}
        Stage::Opening => bar(0.0, state.shown, [palette.done; 2]),
        Stage::Copying(_) => bar(0.0, state.shown, BRAND),
        _ if state.still => {}
        _ => {
            // Eases in at one end and out at the other, and is cut at both.
            let eased = state.travel * state.travel * (3.0 - 2.0 * state.travel);
            let head = eased * 1.35;
            bar((head - 0.35).max(0.0), head.min(1.0), BRAND);
        }
    }
}

unsafe fn draw_content(dc: Handle, state: &Window, scale: f32) {
    let at = |value: f32| (value * scale).round() as i32;
    if !state.icon.is_null() {
        DrawIconEx(dc, at((STAGE_WIDTH - ICON) / 2.0), at(68.0), state.icon, at(ICON), at(ICON), 0, null_mut(), 3);
    }

    SetBkMode(dc, 1);
    let write = |text: &str, size: f32, strong: bool, colour, left: f32, top: f32, right: f32, bottom: f32, format| {
        // The weight is in the name. Asked for in numbers as well, it can be drawn bold twice.
        let face = wide(if strong { "Inter SemiBold" } else { "Inter" });
        let font = CreateFontW(-at(size), 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 5, 0, face.as_ptr());
        let previous = SelectObject(dc, font);
        SetTextColor(dc, reversed(colour));
        let mut area = Rect { left: at(left), top: at(top), right: at(right), bottom: at(bottom) };
        DrawTextW(dc, wide(text).as_ptr(), -1, &mut area, format);
        SelectObject(dc, previous);
        DeleteObject(font);
    };

    let (palette, left, right) = (state.palette, STAGE_WIDTH + EDGE, WIDTH - EDGE);
    let words = 0x10 | 0x800; // wraps, and "&" is a letter
    if !state.version.is_empty() {
        write(&format!("Sürüm {}", state.version), 17.0, true, STAGE_TEXT, 8.0, 216.0, STAGE_WIDTH - 8.0, 242.0, words | 1);
    }
    // A figure while there is one, and otherwise the words in its place.
    if state.stage.progress().is_some() {
        write(&format!("%{:.0}", state.shown * 100.0), 56.0, true, palette.title, left - 2.0, 62.0, right, 134.0, words);
        write(state.stage.title(), 19.0, true, palette.title, left, 142.0, right, 170.0, words);
        write(state.stage.detail(), 14.0, false, palette.text, left, 172.0, right, 224.0, words);
    } else {
        write(state.stage.title(), 26.0, true, palette.title, left, 118.0, right, 154.0, words);
        write(state.stage.detail(), 14.0, false, palette.text, left, 162.0, right, 224.0, words);
    }
}

unsafe fn icon_of(program: &str, size: i32) -> Handle {
    let (mut icon, mut id) = (null_mut(), 0);
    PrivateExtractIconsW(wide(program).as_ptr(), 0, size, size, &mut icon, &mut id, 1, 0);
    icon
}

/// Windows wants blue first.
fn reversed(colour: Colour) -> u32 {
    (colour & 0xFF) << 16 | colour & 0xFF00 | colour >> 16
}

fn wide(text: impl AsRef<OsStr>) -> Vec<u16> {
    text.as_ref().encode_wide().chain(Some(0)).collect()
}
