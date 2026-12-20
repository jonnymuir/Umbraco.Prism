import UIKit
import Capacitor

/// Opens the app's window on the native tab shell, in place of Capacitor's single bridge.
class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    var window: UIWindow?

    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options connectionOptions: UIScene.ConnectionOptions) {
        guard let windowScene = scene as? UIWindowScene else { return }
        let tabs = PrismTabBarController()
        let window = UIWindow(windowScene: windowScene)
        window.rootViewController = tabs
        window.makeKeyAndVisible()
        self.window = window

        SceneDelegateProxy.shared.scene(scene, willConnectTo: session, options: connectionOptions)
        for context in connectionOptions.urlContexts where PrismShell.isOwnSite(context.url) {
            tabs.open(context.url)
        }
    }

    /// A page of the site, from a tapped journey status, opens in the app; anything else goes to Capacitor.
    func scene(_ scene: UIScene, openURLContexts URLContexts: Set<UIOpenURLContext>) {
        let tabs = window?.rootViewController as? PrismTabBarController
        let others = URLContexts.filter { context in
            guard let tabs, PrismShell.isOwnSite(context.url) else { return true }
            tabs.open(context.url)
            return false
        }
        if !others.isEmpty {
            SceneDelegateProxy.shared.scene(scene, openURLContexts: others)
        }
    }

    func scene(_ scene: UIScene, continue userActivity: NSUserActivity) {
        SceneDelegateProxy.shared.scene(scene, continue: userActivity)
    }
}
