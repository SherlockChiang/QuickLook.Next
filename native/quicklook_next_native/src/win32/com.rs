//! Thread-affine ownership of one successful COM initialization.

use std::marker::PhantomData;
use std::rc::Rc;

use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED};

pub(crate) struct StaApartment {
    // COM initialization belongs to this thread; the guard must never be Send or Sync.
    _thread: PhantomData<Rc<()>>,
}

impl StaApartment {
    pub(crate) fn initialize() -> windows::core::Result<Self> {
        // SAFETY: No reserved pointer is supplied. Each successful S_OK/S_FALSE initialization
        // is balanced by this non-Send guard's Drop on the initializing thread.
        unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }.ok()?;
        Ok(Self {
            _thread: PhantomData,
        })
    }
}

impl Drop for StaApartment {
    fn drop(&mut self) {
        // SAFETY: This guard exists only after successful initialization, cannot move across
        // threads, and uniquely owns the obligation to uninitialize once.
        unsafe { CoUninitialize() };
    }
}

#[cfg(test)]
mod tests {
    use super::StaApartment;
    use windows::Win32::Foundation::{CO_E_NOTINITIALIZED, RPC_E_CHANGED_MODE};
    use windows::Win32::System::Com::{
        CoGetApartmentType, CoInitializeEx, CoUninitialize, APTTYPE, APTTYPEQUALIFIER,
        APTTYPEQUALIFIER_IMPLICIT_MTA, APTTYPEQUALIFIER_NONE, APTTYPE_CURRENT, APTTYPE_MAINSTA,
        APTTYPE_MTA, APTTYPE_STA, COINIT_MULTITHREADED,
    };

    fn apartment_type() -> windows::core::Result<(APTTYPE, APTTYPEQUALIFIER)> {
        let mut kind = APTTYPE_CURRENT;
        let mut qualifier = APTTYPEQUALIFIER_NONE;
        // SAFETY: The typed local output slots are aligned, writable and disjoint.
        unsafe { CoGetApartmentType(&mut kind, &mut qualifier) }?;
        Ok((kind, qualifier))
    }

    // Other tests can keep the process MTA alive. A fresh thread may observe it
    // implicitly, but must not own any explicit initialization after teardown.
    fn assert_no_thread_initialization() {
        match apartment_type() {
            Err(error) => assert_eq!(error.code(), CO_E_NOTINITIALIZED),
            Ok(apartment) => assert_eq!(apartment, (APTTYPE_MTA, APTTYPEQUALIFIER_IMPLICIT_MTA)),
        }
    }

    #[test]
    fn nested_sta_scopes_balance_success_and_s_false() {
        std::thread::spawn(|| {
            assert_no_thread_initialization();
            let first = StaApartment::initialize().unwrap();
            let second = StaApartment::initialize().unwrap();
            let sta = apartment_type().unwrap();
            assert!(matches!(sta.0, APTTYPE_STA | APTTYPE_MAINSTA));
            drop(first);
            assert_eq!(
                apartment_type().unwrap(),
                sta,
                "nested initialization must remain active"
            );
            drop(second);
            assert_no_thread_initialization();
        })
        .join()
        .unwrap();
    }

    #[test]
    fn rejected_sta_initialization_does_not_uninitialize_existing_mta() {
        std::thread::spawn(|| {
            // SAFETY: Initialize this fresh thread; the successful call is balanced below.
            unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }
                .ok()
                .unwrap();
            let error = match StaApartment::initialize() {
                Ok(_) => panic!("STA must not replace an initialized MTA"),
                Err(error) => error,
            };
            assert_eq!(error.code(), RPC_E_CHANGED_MODE);
            assert_eq!(
                apartment_type().unwrap(),
                (APTTYPE_MTA, APTTYPEQUALIFIER_NONE)
            );
            // SAFETY: Balance this thread's one successful MTA initialization only.
            unsafe { CoUninitialize() };
            assert_no_thread_initialization();
        })
        .join()
        .unwrap();
    }
}
