// SPDX-License-Identifier: AGPL-3.0-only
mod dispatch;
pub(crate) mod transport;
pub(crate) use dispatch::{ServerContext, serve};
