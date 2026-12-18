#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod assets;
mod cli;
mod platform;
mod runtime;
#[cfg(windows)]
mod tray;
#[cfg(windows)]
mod webview;

fn main() {
    platform::init_runtime();
    let code = cli::run();
    std::process::exit(code);
}
