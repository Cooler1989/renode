//! The settings record of an egs probe as a file, to put into a flash image at 0x1FF000
//! (`make_flash.py ... settings.bin@0x1FF000`).

use std::{env, fs, net::Ipv4Addr, process::exit};

use egs_proto::vendor::{valid_name, Hub, Net};
use egs_settings::{Network, Settings};

const USAGE: &str = "egs-make-settings -o FILE [--ssid NAME [--password TEXT]] [--name NAME] [--hub auto|off|ADDRESS]
                  [--allow ADDRESS[/PREFIX]]... [--update-key HEX]
egs-make-settings --show IMAGE        the settings in a 2 MB flash image (without the password)";

/// The last sector of the flash: `SETTINGS` in egs-update/src/layout.rs.
const OFFSET: usize = 0x1F_F000;

fn fail(why: &str) -> ! {
    eprintln!("{why}\n{USAGE}");
    exit(2)
}

fn address(text: &str) -> [u8; 4] {
    text.parse::<Ipv4Addr>().unwrap_or_else(|_| fail(&format!("not an address: {text}"))).octets()
}

fn show(image: &str) {
    let data = fs::read(image).unwrap_or_else(|e| fail(&format!("{image}: {e}")));
    let record = data.get(OFFSET..OFFSET + egs_settings::RECORD).unwrap_or_else(|| fail("the image is too short"));
    let Some(s) = Settings::decode(record.try_into().unwrap()) else {
        println!("no settings");
        return;
    };
    println!("network: {}", s.network.as_ref().map_or("none", |n| n.ssid.as_str()));
    println!("name: {}", s.name.as_deref().unwrap_or("default"));
    println!("hub: {:?}", s.hub);
    println!("allowed: {:?}", s.allowed);
    println!("update key: {}", if s.update_key.is_some() { "yes" } else { "no" });
}

fn main() {
    let mut args = env::args().skip(1);
    let mut settings = Settings::default();
    let (mut output, mut ssid, mut password) = (None, None, String::new());
    while let Some(option) = args.next() {
        let mut value = || args.next().unwrap_or_else(|| fail(&format!("{option} needs a value")));
        match option.as_str() {
            "-o" => output = Some(value()),
            "--show" => return show(&value()),
            "--ssid" => ssid = Some(value()),
            "--password" => password = value(),
            "--name" => {
                let name = value();
                if !valid_name(&name) {
                    fail("a name has letters, digits and hyphens, and is not longer than a probe's name may be");
                }
                settings.name = Some(name.as_str().try_into().unwrap());
            }
            "--hub" => {
                settings.hub = match value().as_str() {
                    "auto" => Hub::Auto,
                    "off" => Hub::Off,
                    a => Hub::At(address(a)),
                }
            }
            "--allow" => {
                let text = value();
                let (addr, prefix) = text.split_once('/').unwrap_or((&text, "32"));
                let prefix = prefix.parse().ok().filter(|p| *p <= 32).unwrap_or_else(|| fail("bad prefix"));
                settings.allowed.push(Net { addr: address(addr), prefix }).unwrap_or_else(|_| fail("too many hosts"));
            }
            "--update-key" => {
                let text = value();
                let bytes: Option<Vec<u8>> =
                    (0..text.len()).step_by(2).map(|i| u8::from_str_radix(text.get(i..i + 2)?, 16).ok()).collect();
                settings.update_key = bytes.and_then(|b| b.try_into().ok());
                if settings.update_key.is_none() {
                    fail("the key must have 64 hex digits");
                }
            }
            _ => fail(&format!("unknown option {option}")),
        }
    }
    let Some(output) = output else { fail("-o is needed") };
    settings.network = ssid.map(|ssid| Network {
        ssid: ssid.as_str().try_into().unwrap_or_else(|_| fail("the network's name is too long")),
        password: heapless::Vec::from_slice(password.as_bytes()).unwrap_or_else(|_| fail("the password is too long")),
    });
    let record = settings.encode();
    assert_eq!(Settings::decode(&record).as_ref(), Some(&settings), "the firmware could not read this");
    fs::write(&output, record).unwrap_or_else(|e| fail(&format!("{output}: {e}")));
}
