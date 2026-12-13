CC ?= cc
CARGO ?= cargo
PKG_CONFIG ?= pkg-config
PREFIX ?= /usr/local
BINDIR ?= $(PREFIX)/bin

TARGET := oneclick-hotspot-gui
NATIVE_DIR := ../../native
NATIVE_MANIFEST := $(NATIVE_DIR)/Cargo.toml
NATIVE_INCLUDE := $(NATIVE_DIR)/include
HOTSPOT_CORE_A ?= $(NATIVE_DIR)/target/release/libhotspot_core.a

GTK_CFLAGS := $(shell $(PKG_CONFIG) --cflags gtk4 libadwaita-1)
GTK_LIBS := $(shell $(PKG_CONFIG) --libs gtk4 libadwaita-1)

CFLAGS ?= -O2
WARN_CFLAGS := -std=c11 -Wall -Wextra -Werror
ALL_CFLAGS := $(WARN_CFLAGS) $(CFLAGS) -I$(NATIVE_INCLUDE) $(GTK_CFLAGS)
ALL_LDFLAGS := $(LDFLAGS)
ALL_LIBS := $(GTK_LIBS) -lm -lpthread -ldl

.PHONY: all clean install

all: $(TARGET)

# native/Cargo.toml defaults to cdylib+rlib; build the staticlib explicitly when absent.
$(HOTSPOT_CORE_A): $(NATIVE_MANIFEST) $(NATIVE_DIR)/Cargo.lock $(NATIVE_DIR)/src/lib.rs $(NATIVE_DIR)/src/support.rs $(NATIVE_DIR)/src/support/categories.rs
	$(CARGO) rustc --manifest-path $(NATIVE_MANIFEST) --locked --release --lib --crate-type staticlib

$(TARGET): main.c $(NATIVE_INCLUDE)/hotspot_core.h $(HOTSPOT_CORE_A)
	$(CC) $(ALL_CFLAGS) main.c $(HOTSPOT_CORE_A) $(ALL_LDFLAGS) $(ALL_LIBS) -o $(TARGET)

install: $(TARGET)
	install -d "$(DESTDIR)$(BINDIR)"
	install -m 0755 $(TARGET) "$(DESTDIR)$(BINDIR)/$(TARGET)"

clean:
	rm -f $(TARGET)
