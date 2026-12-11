import SwiftUI

// The sheet a ramp test opens once the rider stops pedalling (`RampTestWatch`): the FTP it
// came to, and the choice to end the workout there or ride on. Styled like the setup sheet.

struct FtpResultView: View {
    let ftp: FtpEstimate
    let stop: () -> Void
    let keepRiding: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("RAMP TEST COMPLETE").font(Theme.pixel(10, .black)).kerning(2).foregroundStyle(Theme.lime)
            VStack(alignment: .leading, spacing: 12) {
                Text("Your FTP")
                    .font(.system(size: 20, weight: .bold))
                    .foregroundStyle(Theme.ink)
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text("\(ftp.ftpWatts)")
                        .font(Theme.pixel(56, .black))
                        .foregroundStyle(Theme.lime)
                        .phosphor(Theme.lime, radius: 8)
                    Text("W").font(Theme.pixel(18, .heavy)).foregroundStyle(Theme.inkMuted)
                }
                Text("75% of your best minute, \(Int(ftp.bestWatts.rounded())) W. It stays in the FTP panel until you quit TrainPane.")
                    .font(.system(size: 13))
                    .foregroundStyle(Theme.inkMuted)
                    .lineSpacing(2)
                    .fixedSize(horizontal: false, vertical: true)
                Text("Stop the workout to push it or trash it. If you keep riding, the result updates when you stop.")
                    .font(.system(size: 13))
                    .foregroundStyle(Theme.inkMuted)
                    .lineSpacing(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            HStack(spacing: 10) {
                ChromeButton(title: "Keep riding", glyph: "▷", action: keepRiding)
                Spacer(minLength: 0)
                ChromeButton(title: "Stop workout", glyph: "■", tint: Theme.lime, action: stop)
            }
        }
        .padding(22)
        .frame(width: 460, height: 340, alignment: .topLeading)
        .background(Theme.void)
        .preferredColorScheme(.dark)
    }
}
