import Dispatch
import XCTest

final class PingManagerTests: XCTestCase {
    func testNormalizedInterval() {
        XCTAssertEqual(PingManager.normalizedInterval(7), 5)
        XCTAssertEqual(PingManager.normalizedInterval(0), 1)
        XCTAssertEqual(PingManager.normalizedInterval(100), 60)
        XCTAssertEqual(PingManager.normalizedInterval(45), 30)
    }

    func testHostValidation() {
        XCTAssertTrue(PingManager.isValidHost("8.8.8.8"))
        XCTAssertTrue(PingManager.isValidHost("example.com"))
        XCTAssertTrue(PingManager.isValidHost("fe80::1"))
        XCTAssertTrue(PingManager.isValidHost("fe80::1%en0"))
        XCTAssertFalse(PingManager.isValidHost("-c"))
        XCTAssertFalse(PingManager.isValidHost("bad host"))
        XCTAssertFalse(PingManager.isValidHost("fe80::1%en0%en1"))
        XCTAssertFalse(PingManager.isValidHost(""))
    }

    func testIsIPAddress() {
        XCTAssertTrue(PingManager.isIPAddress("8.8.8.8"))
        XCTAssertTrue(PingManager.isIPAddress("::1"))
        XCTAssertTrue(PingManager.isIPAddress("[fe80::1]"))
        XCTAssertTrue(PingManager.isIPAddress("fe80::1%en0"))
        XCTAssertFalse(PingManager.isIPAddress("example.com"))
        XCTAssertFalse(PingManager.isIPAddress(""))
    }

    func testProbeTimeoutStaysBelowInterval() {
        for interval in PingManager.supportedIntervals {
            let timeout = PingProbe.timeout(forInterval: interval)

            XCTAssertLessThan(timeout, interval)
            XCTAssertGreaterThanOrEqual(timeout, 0.3)
            XCTAssertLessThanOrEqual(timeout, 2)
        }
    }

    func testMonitorsLoopbackHost() {
        let manager = PingManager()
        manager.host = "localhost"
        manager.startPinging()

        let deadline = Date().addingTimeInterval(3)
        while !manager.isConnected && Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
        }

        XCTAssertTrue(manager.isConnected)
        XCTAssertEqual(manager.resolvedIP, "127.0.0.1")
        XCTAssertGreaterThan(manager.latestLatencyMs ?? 0, 0)

        manager.stopPinging()
        XCTAssertFalse(manager.isRunning)
        XCTAssertFalse(manager.isConnected)
    }

    func testRefreshesHostnameAddressWhileMonitoring() {
        let manager = PingManager()
        var lookups = 0
        manager.resolveAddress = { _ in
            lookups += 1
            return lookups == 1 ? "127.0.0.1" : "::1"
        }
        manager.addressRefreshSeconds = 0.1
        manager.host = "refresh.test"
        manager.startPinging()

        let deadline = Date().addingTimeInterval(5)
        while manager.resolvedIP != "::1" && Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
        }

        XCTAssertEqual(manager.resolvedIP, "::1")
        XCTAssertTrue(manager.isRunning)
        manager.stopPinging()
    }

    func testFailedRefreshKeepsAddressAndSamples() {
        let manager = PingManager()
        var lookups = 0
        manager.resolveAddress = { _ in
            lookups += 1
            return lookups == 1 ? "127.0.0.1" : nil
        }
        manager.addressRefreshSeconds = 0.1
        manager.host = "refresh.test"
        manager.startPinging()

        let sampleDeadline = Date().addingTimeInterval(5)
        while manager.pingResults.isEmpty && Date() < sampleDeadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
        }
        let sampleCount = manager.pingResults.count
        XCTAssertGreaterThan(sampleCount, 0)

        RunLoop.current.run(until: Date().addingTimeInterval(0.3))

        XCTAssertEqual(manager.resolvedIP, "127.0.0.1")
        XCTAssertGreaterThanOrEqual(manager.pingResults.count, sampleCount)
        manager.stopPinging()
    }

    func testDiscardsLookupFromStoppedSession() {
        let manager = PingManager()
        let oldLookupStarted = DispatchSemaphore(value: 0)
        let releaseOldLookup = DispatchSemaphore(value: 0)
        let newLookupStarted = DispatchSemaphore(value: 0)
        let releaseNewLookup = DispatchSemaphore(value: 0)
        var lookups = 0
        manager.resolveAddress = { _ in
            lookups += 1
            switch lookups {
            case 1:
                return "127.0.0.1"
            case 2:
                oldLookupStarted.signal()
                _ = releaseOldLookup.wait(timeout: .now() + 2)
                return "::1"
            case 3:
                newLookupStarted.signal()
                _ = releaseNewLookup.wait(timeout: .now() + 2)
                return "127.0.0.1"
            default:
                return "127.0.0.1"
            }
        }
        manager.addressRefreshSeconds = 0.05
        manager.host = "refresh.test"
        manager.startPinging()

        XCTAssertTrue(wait(oldLookupStarted, timeout: 5))

        manager.stopPinging()
        manager.startPinging()
        releaseOldLookup.signal()

        XCTAssertTrue(wait(newLookupStarted, timeout: 5))
        // Let the stopped session's lookup reach the main queue.
        RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        XCTAssertNotEqual(manager.resolvedIP, "::1")

        releaseNewLookup.signal()
        let deadline = Date().addingTimeInterval(5)
        while manager.resolvedIP != "127.0.0.1" && Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
        }

        XCTAssertEqual(manager.resolvedIP, "127.0.0.1")
        manager.stopPinging()
    }

    /// Wait on a semaphore while still pumping the main run loop, so manager
    /// updates and timers keep moving.
    private func wait(_ semaphore: DispatchSemaphore, timeout: TimeInterval) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if semaphore.wait(timeout: .now()) == .success { return true }
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
        }
        return semaphore.wait(timeout: .now()) == .success
    }
}
